// One router per tech. Design: docs/routing-design.md.
//
// 0.7.0-dev, player's rule: everything else is removed, the game's own workflow does the rest.
// The mod does one thing only: a machine (fabricator, component factory, refinery...) that has
// a recipe and misses inputs FORCE-PULLS the items it misses from the conveyors directly
// connected to its input stacks, up to its missing count. No jobs, no silo logic, no filters,
// no route map, no reservations.
// 0.7.1-dev adds one nudge: a machine stuck on the same missing inputs for 20 s gets its game
// search refreshed, and an idle factory is asked for any missing type nobody is making.
// 1.1.0-dev: no more search refresh; the game's own search is fixed instead (SearchDedup.cs):
// it no longer re-walks the same conveyors until its 1,000,000-step cap (the 3+ s lag spikes).

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

public class TechRouter
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly FieldInfo s_InputStacks = typeof(ModuleItemConsume).GetField("m_InputStacks", Any);

    readonly FabricatorRoutingMod m_Mod;
    readonly Tank m_Tech;
    int m_LastHeartbeat = -1;
    int m_Pulled, m_Forced, m_Failed;
    readonly Dictionary<string, int> m_FailReasons = new Dictionary<string, int>();
    float m_NextSummary;

    // scratch
    readonly Dictionary<ItemTypeInfo, int> m_Missing = new Dictionary<ItemTypeInfo, int>();
    readonly List<Visible> m_Items = new List<Visible>();

    public TechRouter(FabricatorRoutingMod mod, Tank tech)
    {
        m_Mod = mod;
        m_Tech = tech;
    }

    public bool IsValid { get { return m_Tech != null && m_Tech.blockman != null && m_Tech.Holders != null; } }

    public void Shutdown()
    {
        try { if (IsValid) UnhookBlockEvents(true); }
        catch (Exception e) { m_Mod.LogError("shutdown", e); }
    }

    public void Tick(float now)
    {
        if (!IsValid) return;
        HookBlockEvents();
        WrapHandlers();   // every frame, so a new block is wrapped before the game's next search
        int hb = m_Tech.Holders.HeartbeatCount;   // work in step with the game's item passing
        if (hb == m_LastHeartbeat) return;
        m_LastHeartbeat = hb;

        foreach (ModuleItemConsume m in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            if (m != null) { PullFor(m); WatchProgress(m, now); Unstick(m, now); }

        if (now >= m_NextSummary)
        {
            m_NextSummary = now + 30f;
            if (m_Pulled > 0 || m_Failed > 0 || m_Wrapped > 0 || DedupSearchHandler.Skipped > 0)
            {
                var sb = new StringBuilder();
                sb.Append("tech '").Append(m_Tech.name).Append("', last 30s: pulled ").Append(m_Pulled)
                  .Append(" (forced ").Append(m_Forced).Append("), failed ").Append(m_Failed)
                  .Append("; game search: handlers wrapped ").Append(m_Wrapped)
                  .Append(", expanded ").Append(DedupSearchHandler.Expanded).Append(", repeats skipped ").Append(DedupSearchHandler.Skipped)
                  .Append(", searches ").Append(DedupSearchHandler.Searches).Append(", biggest ").Append(DedupSearchHandler.BiggestSearch)
                  .Append(" expansions in ").Append(DedupSearchHandler.BiggestContexts).Append(" filter/factory contexts")
                  .Append(", useless factory branches cut ").Append(DedupSearchHandler.Pruned)
                  .Append("; blocks placed/removed: ").Append(LogicBlocksPassed).Append(" logistics (searches rebuilt), ")
                  .Append(PlainBlocksSkipped).Append(" plain (no rebuild)");
                if (m_Failed > 0)
                {
                    sb.Append(" [");
                    bool first = true;
                    foreach (KeyValuePair<string, int> kv in m_FailReasons)
                    {
                        if (!first) sb.Append(", ");
                        sb.Append(kv.Key).Append(" x").Append(kv.Value);
                        first = false;
                    }
                    sb.Append(']');
                }
                m_Mod.Log(sb.Append('.').ToString());
            }
            m_Pulled = m_Forced = m_Failed = m_Wrapped = 0;
            DedupSearchHandler.Expanded = DedupSearchHandler.Skipped = 0;
            DedupSearchHandler.Searches = DedupSearchHandler.BiggestSearch = DedupSearchHandler.BiggestContexts = 0;
            DedupSearchHandler.Pruned = 0;
            LogicBlocksPassed = PlainBlocksSkipped = 0;
            m_FailReasons.Clear();
        }
    }

    void PullFor(ModuleItemConsume m)
    {
        if (m.Recipe == null) return;
        List<ItemTypeInfo> remaining = m.InputsRemaining;
        if (remaining == null || remaining.Count == 0) return;
        ModuleItemHolder.Stack[] inputs = s_InputStacks != null ? s_InputStacks.GetValue(m) as ModuleItemHolder.Stack[] : null;
        if (inputs == null) return;

        // missing = remaining inputs minus what already sits in its input stacks
        m_Missing.Clear();
        foreach (ItemTypeInfo t in remaining)
        {
            int c; m_Missing.TryGetValue(t, out c); m_Missing[t] = c + 1;
        }
        foreach (ModuleItemHolder.Stack s in inputs)
            if (s != null)
                foreach (Visible v in s.items)
                {
                    int c;
                    if (v != null && v.m_ItemType != null && m_Missing.TryGetValue(v.m_ItemType, out c)) m_Missing[v.m_ItemType] = c - 1;
                }

        foreach (ModuleItemHolder.Stack input in inputs)
        {
            if (input == null || input.connectedNeighbourStacks == null) continue;
            foreach (ModuleItemHolder.Stack nb in input.connectedNeighbourStacks)
            {
                // only conveyors next to the machine
                if (nb == null || nb.myHolder == null || nb.myHolder == input.myHolder || nb.myHolder.Conveyor == null) continue;
                m_Items.Clear();
                foreach (Visible v in nb.items)
                {
                    int c;
                    if (v != null && v.isActive && v.m_ItemType != null && m_Missing.TryGetValue(v.m_ItemType, out c) && c > 0)
                        m_Items.Add(v);
                }
                foreach (Visible v in m_Items)
                {
                    int c;
                    if (!m_Missing.TryGetValue(v.m_ItemType, out c) || c <= 0) continue;
                    if (!ForcePull(input, v, nb)) continue;
                    m_Missing[v.m_ItemType] = c - 1;
                    m_Pulled++;
                }
            }
        }
    }

    // ------------------------------------------------------------------ nudging stalled machines
    // 0.7.1-dev: the game's search for what to ask the factories fails on big bases ("Recursion
    // error in item list request search"), so a fabricator can get its first components and
    // never ask for the last one. When a machine with a recipe has made no progress (same
    // missing inputs) for StallSeconds, nudge it, at most once per NudgeEverySeconds: for each
    // missing type no machine on the tech is making, ask one idle machine that can make it
    // (MakeRecipeRequest, the game's own order). (The search refresh of 0.7.1-1.0.1 is gone.)
    const float StallSeconds = 20f;
    const float NudgeEverySeconds = 60f;
    static readonly FieldInfo s_ItemListRequest = typeof(ModuleItemConsume).GetField("m_ItemListRequest", Any);

    class Watch { public int Need; public float Since; public float LastNudge = -1000f; }
    readonly Dictionary<int, Watch> m_Watches = new Dictionary<int, Watch>();

    void WatchProgress(ModuleItemConsume m, float now)
    {
        int id = m.GetInstanceID();
        List<ItemTypeInfo> remaining = m.Recipe != null ? m.InputsRemaining : null;
        if (remaining == null || remaining.Count == 0) { m_Watches.Remove(id); return; }
        // cheap fingerprint of the missing list (no string building every heartbeat)
        int need = remaining.Count;
        foreach (ItemTypeInfo t in remaining) need = need * 31 + (t != null ? t.GetHashCode() : 0);
        Watch w;
        if (!m_Watches.TryGetValue(id, out w)) { w = new Watch(); m_Watches[id] = w; w.Need = need + 1; }
        if (w.Need != need) { w.Need = need; w.Since = now; return; }   // progress: restart the clock
        if (now - w.Since < StallSeconds || now - w.LastNudge < NudgeEverySeconds) return;
        w.LastNudge = now;
        Nudge(m, remaining, now);
    }

    // A nudge only orders idle factories. The search refresh it did in 1.0.0 (and as a last
    // resort in 1.0.1-dev) re-ran the game's failing search, a 3+ s frame each time: removed.
    void Nudge(ModuleItemConsume m, List<ItemTypeInfo> remaining, float now)
    {
        var report = new StringBuilder("nudge: ").Append(BlockName(m)).Append(" stuck missing");
        bool anyProgressPossible = false;
        var done = new HashSet<ItemTypeInfo>();
        foreach (ItemTypeInfo type in remaining)
        {
            if (!done.Add(type)) continue;
            report.Append(' ').Append(type);
            if (SomeoneMakes(type)) { report.Append(" (being made)"); anyProgressPossible = true; continue; }
            ModuleItemConsume maker = null;
            foreach (ModuleItemConsume f in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            {
                if (f == null || f == m || f.Recipe != null || !f.ConvertsToType(type)) continue;
                RecipeTable.Recipe recipe = f.GetRecipeProducing(type);
                if (recipe == null || !f.CanAcceptRecipeRequest(recipe)) continue;
                try { f.MakeRecipeRequest(recipe, m.WantedItemWarningBitfield); maker = f; break; }
                catch (Exception e) { m_Mod.LogError("make recipe request", e); }
            }
            if (maker != null) anyProgressPossible = true;
            report.Append(maker != null ? " (asked " + BlockName(maker) + ")" : " (no idle machine can make it)");
            if (maker == null) AppendMakerStates(report, type, m);
            AppendWhere(report, type, true);
        }

        m_Mod.Log(report.Append('.').ToString());
    }

    // ------------------------------------------------------------------ fixing the game's search
    // 1.1.0-dev: wrap every item holder's search handler (see SearchDedup.cs) so the game's
    // search expands each conveyor once per route instead of millions of times. Replaces the
    // 1.0.3-dev "hold" (which kept old searches, and a fabricator stopped asking the network).
    int m_Wrapped;

    // 1.1.5-dev: the game searches as soon as the save loads, before the first tech scan (every
    // 2 s) wraps the handlers. Those vanilla searches hit the 1,000,000-step cap ("Recursion
    // error" x4 in the log), so each fabricator kept a CUT-OFF search for the whole session
    // (nothing dirtied it: "searches 0"): components ordered one at a time, the last one never.
    // So after this router's first wrap, flag every machine's search dirty: it is rebuilt with the dedupe.
    bool m_Rebuilt;
    static readonly MethodInfo s_FlagDirty = typeof(ItemListRequest).GetMethod("FlagStructureAsDirty", Any);

    void WrapHandlers()
    {
        m_Wrapped += DedupSearchHandler.WrapAll(m_Tech);
        if (m_Rebuilt || s_FlagDirty == null || s_ItemListRequest == null) return;
        m_Rebuilt = true;
        int n = 0;
        foreach (ModuleItemConsume m in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            object req = m != null ? s_ItemListRequest.GetValue(m) : null;
            if (req == null) continue;
            s_FlagDirty.Invoke(req, null);
            n++;
        }
        m_Mod.Log("asked " + n + " machines to rebuild their item search with the fix (searches made before the mod started were cut off).");
    }

    // ------------------------------------------------------------------ plain blocks don't rebuild searches
    // 1.2.1-dev. From the IL: TechHolders subscribes OnBlockAddedOrRemoved to the tech's
    // AttachEvent and DetachEvent. It re-places the stack arrows and sends CraftingSetupChanged,
    // and every machine (ModuleItemConsume.OnCraftingSetupChanged) then flags its item search
    // dirty: the next heartbeat rebuilds every search, for ANY block (a plain GSO cube too).
    // A block without an item holder or recipe provider can't change what the searches find, so
    // the game's handler now runs with CraftingSetupChanged silenced for those blocks. Logistics
    // blocks still go through untouched.
    static readonly MethodInfo s_OnBlockAddedOrRemoved = typeof(TechHolders).GetMethod("OnBlockAddedOrRemoved", Any);
    Action<TankBlock, Tank> m_GameBlockHandler, m_OurBlockHandler;
    Action<Tank> m_OurRecycled;
    TechHolders m_HookedHolders;
    public int PlainBlocksSkipped, LogicBlocksPassed;

    void HookBlockEvents()
    {
        if (m_HookedHolders != null || s_OnBlockAddedOrRemoved == null) return;
        TechHolders h = m_Tech.Holders;
        m_GameBlockHandler = (Action<TankBlock, Tank>)Delegate.CreateDelegate(typeof(Action<TankBlock, Tank>), h, s_OnBlockAddedOrRemoved);
        m_OurBlockHandler = OnBlockAddedOrRemoved;
        m_OurRecycled = OnTechRecycled;
        m_Tech.AttachEvent.Unsubscribe(m_GameBlockHandler);
        m_Tech.DetachEvent.Unsubscribe(m_GameBlockHandler);
        m_Tech.AttachEvent.Subscribe(m_OurBlockHandler);
        m_Tech.DetachEvent.Subscribe(m_OurBlockHandler);
        m_Tech.TankRecycledEvent.Subscribe(m_OurRecycled);
        m_HookedHolders = h;
    }

    // putGameBack: false when the tech is being recycled (the game unsubscribes its own handler
    // then, and checks nothing is left on the tech's events).
    void UnhookBlockEvents(bool putGameBack)
    {
        if (m_HookedHolders == null) return;
        m_Tech.AttachEvent.Unsubscribe(m_OurBlockHandler);
        m_Tech.DetachEvent.Unsubscribe(m_OurBlockHandler);
        if (putGameBack)
        {
            m_Tech.TankRecycledEvent.Unsubscribe(m_OurRecycled);
            m_Tech.AttachEvent.Subscribe(m_GameBlockHandler);
            m_Tech.DetachEvent.Subscribe(m_GameBlockHandler);
        }
        m_HookedHolders = null;
    }

    void OnTechRecycled(Tank tech)
    {
        try { UnhookBlockEvents(false); }
        catch (Exception e) { m_Mod.LogError("tech recycled", e); }
    }

    void OnBlockAddedOrRemoved(TankBlock block, Tank tech)
    {
        TechHolders h = m_HookedHolders;
        if (h == null) return;
        bool logistics = !DedupSearchHandler.Enabled || block == null
            || block.GetComponent<ModuleItemHolder>() != null || block.GetComponent<ModuleRecipeProvider>() != null;
        if (logistics)
        {
            LogicBlocksPassed++;
            m_GameBlockHandler(block, tech);
            return;
        }
        PlainBlocksSkipped++;
        EventNoParams saved = h.CraftingSetupChanged;
        h.CraftingSetupChanged = default(EventNoParams);
        try { m_GameBlockHandler(block, tech); }
        finally { h.CraftingSetupChanged = saved; }
    }

    // ------------------------------------------------------------------ crafts stuck after a reload
    // 1.1.1-dev. Seen in game: a fabricator on repeat, left alone far away, came back with every
    // input at 1/1 and never produced again. From the IL (ModuleItemConsume):
    //  - TryBeginOperating moves the last input into the operate slot and sets
    //    m_FirstOperatingHeartbeat; OnOperate calls FinishOperating only on the heartbeat where
    //    OperatingBeatsLeft (= m_FirstOperatingHeartbeat + recipe beats - HeartbeatCount) is
    //    exactly 1;
    //  - loading the block restores m_FirstOperatingHeartbeat as -(beats already done), which
    //    assumes the tech's HeartbeatCount restarts at 0. If it doesn't, beats left goes straight
    //    below 1, FinishOperating never runs, and TryBeginOperating waits forever for an input in
    //    the consume slot (that input is already in the operate slot).
    // Fix: a machine with a recipe, nothing left to receive, not operating, an empty consume slot
    // and nothing queued for output, for UnstickSeconds, gets its timer set to 2 beats left: the
    // game then finishes the craft itself on the next heartbeat (repeat mode carries on).
    const float UnstickSeconds = 10f;
    static readonly FieldInfo s_Progress = typeof(ModuleItemConsume).GetField("m_ConsumeProgress", Any);
    static readonly FieldInfo s_FirstOperatingHeartbeat = typeof(ModuleItemConsume).GetField("m_FirstOperatingHeartbeat", Any);
    static readonly FieldInfo s_Consume = typeof(ModuleItemConsume).GetField("m_Consume", Any);
    static readonly MethodInfo s_BeatsLeft = typeof(ModuleItemConsume).GetMethod("get_OperatingBeatsLeft", Any);
    readonly Dictionary<int, float> m_StuckSince = new Dictionary<int, float>();

    void Unstick(ModuleItemConsume m, float now)
    {
        int id = m.GetInstanceID();
        if (!LooksStuck(m)) { m_StuckSince.Remove(id); return; }
        float since;
        if (!m_StuckSince.TryGetValue(id, out since)) { m_StuckSince[id] = now; return; }
        if (now - since < UnstickSeconds) return;
        m_StuckSince[id] = now;   // try again later if it is still stuck
        try
        {
            int beatsLeft = (int)s_BeatsLeft.Invoke(m, null);
            int first = (int)s_FirstOperatingHeartbeat.GetValue(m);
            // beatsLeft = first + beats - heartbeat, so adding (2 - beatsLeft) gives 2 beats left
            s_FirstOperatingHeartbeat.SetValue(m, first + (2 - beatsLeft));
            m_Mod.Log("unstick: " + BlockName(m) + " had all its inputs but its craft timer was lost (beats left " + beatsLeft + "); finishing the craft.");
        }
        catch (Exception e) { m_Mod.LogError("unstick", e); }
    }

    static bool LooksStuck(ModuleItemConsume m)
    {
        if (s_Progress == null || s_FirstOperatingHeartbeat == null || s_Consume == null || s_BeatsLeft == null) return false;
        if (m.Recipe == null || m.IsOperating) return false;
        List<ItemTypeInfo> remaining = m.InputsRemaining;
        if (remaining == null || remaining.Count > 0) return false;
        ModuleItemConsume.Progress p = (ModuleItemConsume.Progress)s_Progress.GetValue(m);
        if (p.outputQueue != null && p.outputQueue.Count > 0) return false;
        ModuleItemHolder.StackHandle consume = s_Consume.GetValue(m) as ModuleItemHolder.StackHandle;
        if (consume == null || consume.stack == null || consume.stack.items.Count > 0) return false;
        if (m.block == null || m.block.tank == null) return false;
        return true;
    }

    // 1.2.2-dev diagnostic: after a reload, two factories stayed busy making nothing and the
    // fabricator's last component never came. For each machine that could make the type, log
    // what holds it: its recipe, who asked for it (1 = player, locked; 2 = another machine,
    // cancelled by the game when not asked again each heartbeat), what it still misses, whether
    // it's operating, beats left, and items waiting to go out.
    static readonly FieldInfo s_LastBuildRequest = typeof(ModuleItemConsume).GetField("m_LastBuildRequestHeartbeat", Any);

    void AppendMakerStates(StringBuilder sb, ItemTypeInfo type, ModuleItemConsume asker)
    {
        sb.Append(" {");
        bool first = true;
        foreach (ModuleItemConsume f in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (f == null || f == asker || !f.ConvertsToType(type)) continue;
            if (!first) sb.Append("; ");
            first = false;
            sb.Append(BlockName(f));
            try
            {
                RecipeTable.Recipe r = f.Recipe;
                if (r == null) { sb.Append(" no recipe"); }
                else
                {
                    sb.Append(" making");
                    if (r.m_OutputItems != null)
                        foreach (RecipeTable.Recipe.ItemSpec o in r.m_OutputItems)
                            if (o != null) sb.Append(' ').Append(o.m_Item);
                }
                if (s_Progress != null)
                {
                    ModuleItemConsume.Progress p = (ModuleItemConsume.Progress)s_Progress.GetValue(f);
                    sb.Append(", requester ").Append((int)p.requester).Append(", repeat ").Append(p.repeatRecipe)
                      .Append(", output queue ").Append(p.outputQueue != null ? p.outputQueue.Count : 0);
                }
                List<ItemTypeInfo> rem = r != null ? f.InputsRemaining : null;
                sb.Append(", missing ").Append(rem != null ? rem.Count : 0).Append(", operating ").Append(f.IsOperating);
                if (r != null && s_BeatsLeft != null) sb.Append(", beats left ").Append(s_BeatsLeft.Invoke(f, null));
                if (s_LastBuildRequest != null)
                    sb.Append(", last asked ").Append(m_Tech.Holders.HeartbeatCount - (int)s_LastBuildRequest.GetValue(f)).Append(" beats ago");
                RecipeTable.Recipe want = f.GetRecipeProducing(type);
                sb.Append(", would accept ").Append(want != null && f.CanAcceptRecipeRequest(want));
            }
            catch (Exception e) { sb.Append(" (state unreadable: ").Append(e.GetType().Name).Append(')'); }
        }
        sb.Append('}');
    }

    bool SomeoneMakes(ItemTypeInfo type)
    {
        foreach (ModuleItemConsume f in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (f == null || f.Recipe == null || f.Recipe.m_OutputItems == null) continue;
            foreach (RecipeTable.Recipe.ItemSpec spec in f.Recipe.m_OutputItems)
                if (spec != null && spec.m_Item == type) return true;
        }
        return false;
    }

    // 1.1.2-dev diagnostic for stalls ("the refinery doesn't take green and red-orange out of the
    // silo"). A silo only releases an item toward the next hop the game assigned to it
    // (ModuleItemStore.CanReleaseItem → TechHolders.GetRequestedItemNextHop), and an item gets
    // one only when a machine's search asks for it. So for each missing type, log how many sit in
    // silos and on belts, and how many of those the game has asked for. For a type a factory
    // makes (refined chunk, component), also log the factory and the same for its inputs.
    void AppendWhere(StringBuilder sb, ItemTypeInfo type, bool withMakers)
    {
        int inSilo = 0, siloAsked = 0, onBelt = 0, beltAsked = 0;
        string hop = null;
        TechHolders holders = m_Tech.Holders;
        foreach (ModuleItemHolder h in m_Tech.blockman.IterateBlockComponents<ModuleItemHolder>())
        {
            if (h == null) continue;
            bool silo = h.GetComponent<ModuleItemStore>() != null;
            if (!silo && h.Conveyor == null) continue;
            foreach (ModuleItemHolder.Stack s in h.Stacks)
            {
                if (s == null) continue;
                foreach (Visible v in s.items)
                {
                    if (v == null || v.m_ItemType == null || v.m_ItemType != type) continue;
                    bool asked = holders != null && holders.IsItemRequested(v);
                    if (silo) { inSilo++; if (asked) siloAsked++; } else { onBelt++; if (asked) beltAsked++; }
                    if (asked && silo && hop == null)
                    {
                        ModuleItemHolder.Stack next = holders.GetRequestedItemNextHop(v);
                        hop = next != null && next.myHolder != null && next.myHolder.block != null ? next.myHolder.block.name : "none";
                    }
                }
            }
        }
        sb.Append(" [silos ").Append(inSilo).Append(" (asked ").Append(siloAsked);
        if (hop != null) sb.Append(", next hop ").Append(hop);
        sb.Append("), belts ").Append(onBelt).Append(" (asked ").Append(beltAsked).Append(")");
        if (withMakers)
        {
            foreach (ModuleItemConsume f in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            {
                if (f == null || !f.ConvertsToType(type)) continue;
                RecipeTable.Recipe r = f.GetRecipeProducing(type);
                // (a refinery or other non-manual machine never has a "current recipe": it takes
                // every order, so busy/idle only means something for one-recipe machines)
                sb.Append("; maker ").Append(BlockName(f));
                if (f.Recipe != null && f.InputsRemaining != null) sb.Append(" busy missing ").Append(f.InputsRemaining.Count);
                if (r != null && r.m_InputItems != null)
                    foreach (RecipeTable.Recipe.ItemSpec spec in r.m_InputItems)
                        if (spec != null && spec.m_Item != null) { sb.Append("; input ").Append(spec.m_Item); AppendWhere(sb, spec.m_Item, false); }
                break;
            }
        }
        sb.Append(']');
    }

    // Block names are per type ("GSO_ComponentFactory_323"), so add the position on the tech.
    static string BlockName(ModuleItemConsume m)
    {
        if (m == null || m.block == null) return "?";
        Vector3 p = m.block.transform.localPosition;
        return "'" + m.block.name + "' at (" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z) + ")";
    }

    // Take `v` into `to`; if the game's filters refuse it, take it anyway. Only real limits
    // stop it: full stack, wrong type, player holds it, item still moving (retried next heartbeat).
    bool ForcePull(ModuleItemHolder.Stack to, Visible v, ModuleItemHolder.Stack from)
    {
        ModuleItemHolder.AcceptResult res = to.CanAccept(v, from, ModuleItemHolder.PassType.Pass);
        if (res.IsSuccess)
        {
            res = to.Take(v, false, false);
            if (res.IsSuccess) return true;
        }
        if (res.FailReason == ModuleItemHolder.ResultCode.AcceptFilterFail || res.FailReason == ModuleItemHolder.ResultCode.ReleaseFilterFail)
        {
            ModuleItemHolder.AcceptResult forced = to.Take(v, true, false);
            if (forced.IsSuccess) { m_Forced++; return true; }
            res = forced;
        }
        if (res.FailReason == ModuleItemHolder.ResultCode.ItemHoldBlocked) return false;   // still moving: next heartbeat
        m_Failed++;
        string key = res.FailReason.ToString();
        int n; m_FailReasons.TryGetValue(key, out n); m_FailReasons[key] = n + 1;
        return false;
    }

    // Filters registered by earlier builds in this game session stay on the blocks: just say yes.
    public bool AllowAccept(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass) { return true; }
    public bool AllowRelease(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass) { return true; }
}
