// Fix for the game's "Recursion error in item list request search" (1.1.0-dev).
//
// What the game does (read from Assembly-CSharp IL, ItemListRequest):
//  - BuildSearchStructure is a breadth-first search from a machine back to the item sources,
//    capped at 1,000,000 node expansions. Hitting the cap logs "Recursion error…", and those
//    million expansions are the 3+ s frozen frame.
//  - PushNode only refuses a block already visited by this search when that block is on the
//    CURRENT path (an ancestor) with no converter in between. A block reached again by ANOTHER
//    route is queued and expanded again. On a base with many merging conveyors the number of
//    routes explodes, and the search re-walks the same conveyors until the cap.
//
// The fix, without Harmony: every block's ModuleItemHolder.ItemRequestHandler (a public
// interface field, only null-checked and called by the game) is wrapped. The wrapper lets the
// game's handler expand a stack the first time a search reaches it from a given previous stack
// within a given filter/factory context (1.1.1-dev; 1.1.0-dev used the pipe object), and
// answers "nothing here" (ItemSearchAvailableItems.None) to any
// later arrival. The search is breadth-first, so the first arrival is the shortest route.
// The filters and factories passed are part of the key: a factory that must make the item
// first starts a new context, so that recursion still works.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

public class DedupSearchHandler : ItemSearchHandler
{
    public readonly ItemSearchHandler Inner;
    public DedupSearchHandler(ItemSearchHandler inner) { Inner = inner; }

    // On while the mod is active; when off, the wrapper just passes everything through.
    public static bool Enabled;
    public static int Expanded, Skipped;

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly FieldInfo s_RequestId = typeof(ItemListRequest).GetField("s_RequestId", Any);
    static readonly FieldInfo s_CurNode = typeof(ItemListRequest).GetField("m_CurNode", Any);
    static FieldInfo s_NodePipe;   // ItemListRequest+Node.itemPipe (private nested type)

    static int s_LastId = int.MinValue;
    static ItemListRequest s_LastRequest;
    static readonly Dictionary<int, HashSet<Visit>> s_Seen = new Dictionary<int, HashSet<Visit>>();

    // per-search stats for the log: number of searches, biggest search, contexts in it
    public static int Searches, BiggestSearch, BiggestContexts;
    static int s_ThisSearch;

    static void EndSearch()
    {
        if (s_ThisSearch == 0) return;
        Searches++;
        if (s_ThisSearch > BiggestSearch) { BiggestSearch = s_ThisSearch; BiggestContexts = s_CtxIds.Count + 1; }
        s_ThisSearch = 0;
    }

    class RefEq : IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
    }

    public void HandleExpandSearch(ItemSearcher builder, ModuleItemHolder.Stack entryStack, ModuleItemHolder.Stack prevStack, out ItemSearchAvailableItems availItems)
    {
        bool opensPipe = OpensPipe(entryStack, prevStack);
        if (Enabled && entryStack != null && !opensPipe && (Inner is ModuleItemConsume || Inner is ModuleItemFilter))
        {
            // 1.1.4-dev: an arrival that opens no pipe (refinery reached from its input side,
            // filter reached from its pull stack) does nothing in the game's code: let it through
            // and don't count it, or it would block the real arrival later (1.1.3-dev bug).
            Inner.HandleExpandSearch(builder, entryStack, prevStack, out availItems);
            return;
        }
        if (Enabled && opensPipe && entryStack != null && IsUselessConverter(builder as ItemListRequest, Inner as ItemSearchConverter))
        {
            // 1.2.1-dev: what the game does for a factory that can't take orders: offer what's
            // in its output stack, open no branch behind it.
            Pruned++;
            availItems = ItemSearchAvailableItems.ProcessedAndNonProcessed;
            return;
        }
        if (Enabled && entryStack != null && FirstVisit(builder as ItemListRequest, entryStack, prevStack, opensPipe))
        {
            Expanded++;
            Inner.HandleExpandSearch(builder, entryStack, prevStack, out availItems);
            return;
        }
        if (!Enabled || entryStack == null)
        {
            Inner.HandleExpandSearch(builder, entryStack, prevStack, out availItems);
            return;
        }
        Skipped++;
        availItems = ItemSearchAvailableItems.None;
    }

    // 1.1.3-dev: a factory/refinery (PushConverter) or filter (PushFilter) opens a NEW pipe each
    // time it is expanded, i.e. once per previous stack. With the dedupe, the stacks behind it
    // were then split between those sibling pipes (each belt goes to whichever pipe reached it
    // first). The game's build pass takes the first sibling that works, and in the partial pass a
    // missing raw ore counts as fine, so it ordered the refinery from a sibling without the green
    // ore silo and never asked for the ore ("silos 221 (asked 0)"). Converters and filters are
    // now expanded once per context (key: holder, no previous stack), so one pipe holds it all.
    // From the IL: ModuleItemConsume.HandleExpandSearch pushes a converter only when the search
    // enters by its output stack (m_Output.stack) and it can honour requests; ModuleItemFilter
    // pushes a filter unless the search came from its pull stack (PullFromStack).
    static readonly FieldInfo s_Output = typeof(ModuleItemConsume).GetField("m_Output", Any);
    static FieldInfo s_HandleStack;
    static readonly MethodInfo s_PullFromStack = typeof(ModuleItemFilter).GetMethod("get_PullFromStack", Any);

    bool OpensPipe(ModuleItemHolder.Stack entry, ModuleItemHolder.Stack prev)
    {
        if (entry == null) return false;
        ModuleItemConsume c = Inner as ModuleItemConsume;
        if (c != null)
        {
            object handle = s_Output != null ? s_Output.GetValue(c) : null;
            if (handle == null) return false;
            if (s_HandleStack == null) s_HandleStack = handle.GetType().GetField("stack", Any);
            return s_HandleStack != null && ReferenceEquals(s_HandleStack.GetValue(handle), entry);
        }
        ModuleItemFilter f = Inner as ModuleItemFilter;
        if (f != null)
        {
            object pull = s_PullFromStack != null ? s_PullFromStack.Invoke(f, null) : null;
            return pull == null || !ReferenceEquals(pull, prev);
        }
        return false;
    }

    // Starts fresh state when a new search begins; false when the search can't be tracked.
    static bool TrackSearch(ItemListRequest req)
    {
        if (req == null || s_RequestId == null || s_CurNode == null) return false;
        int id = (int)s_RequestId.GetValue(null);
        if (id != s_LastId || !ReferenceEquals(req, s_LastRequest))
        {
            EndSearch();
            s_Seen.Clear();
            s_PipeCtx.Clear();
            s_CtxIds.Clear();
            s_NeededByPipe.Clear();
            s_LastId = id;
            s_LastRequest = req;
        }
        return true;
    }

    // The pipe of the node the search is expanding (null for the root).
    static object CurrentPipe(ItemListRequest req)
    {
        object node = s_CurNode.GetValue(req);
        if (node == null) return null;
        if (s_NodePipe == null) s_NodePipe = node.GetType().GetField("itemPipe", Any);
        return s_NodePipe != null ? s_NodePipe.GetValue(node) : null;
    }

    // ------------------------------------------------------------------ useless factory branches
    // 1.2.1-dev. A rebuild was still ~389,000 expansions in 1,237 filter/factory contexts: every
    // factory reachable by belt opens a branch (ItemListRequest.PushConverter), and behind it
    // every belt is walked again, up to 5 factories deep (ItemPipe.CanAddConverter). Most of
    // those branches can never be used: the game's build pass only asks a branch's factory for
    // an item its parent needs (ItemPipeConverter.TryBuildItem -> GetRecipeProducing).
    // So each branch gets the set of items it can be asked for:
    //  - the root: everything (1.2.2-dev);
    //  - a factory branch: inputs of the factory's recipes whose output its parent needs;
    //  - a filter branch: same as its parent.
    // A factory none of whose recipes makes an item of that set gets no branch (e.g. a refinery
    // behind a fabricator that uses no bricks, a component factory behind a refinery).
    // Unknown recipes = no cut.
    public static int Pruned;
    static readonly Dictionary<object, HashSet<ItemTypeInfo>> s_NeededByPipe = new Dictionary<object, HashSet<ItemTypeInfo>>(new RefEq());

    static bool IsUselessConverter(ItemListRequest req, ItemSearchConverter conv)
    {
        if (conv == null || !TrackSearch(req)) return false;
        HashSet<ItemTypeInfo> needed = NeededFor(CurrentPipe(req), req);
        if (needed == null) return false;
        bool anyRecipe = false;
        foreach (RecipeTable.Recipe r in conv.GetAllRecipes())
        {
            if (r == null || r.m_OutputItems == null) continue;
            anyRecipe = true;
            foreach (RecipeTable.Recipe.ItemSpec o in r.m_OutputItems)
                if (o != null && needed.Contains(o.m_Item)) return false;
        }
        return anyRecipe;
    }

    static HashSet<ItemTypeInfo> NeededFor(object pipe, ItemListRequest req)
    {
        // 1.2.2-dev: no cut at the root. The fabricator's GetAllRecipes may not hold the block it
        // is making (a GeoCorp battery on the HE fabricator), and 1.2.1-dev then cut every factory
        // that makes its components: after a reload the search ordered nothing.
        if (pipe == null) return null;
        HashSet<ItemTypeInfo> n;
        if (s_NeededByPipe.TryGetValue(pipe, out n)) return n;
        object parent = s_Parent != null ? s_Parent.GetValue(pipe) : null;
        HashSet<ItemTypeInfo> pn = NeededFor(parent, req);
        bool converter;
        object src = SourceOf(pipe, out converter);
        n = converter ? InputsFor(src as ItemSearchConverter, pn) : pn;
        s_NeededByPipe[pipe] = n;
        return n;
    }


    // Inputs of the converter's recipes that make something in `wanted` (all recipes if wanted
    // is null). null = unknown (no recipes, or the parent is unknown and this is not the root).
    static HashSet<ItemTypeInfo> InputsFor(ItemSearchConverter conv, HashSet<ItemTypeInfo> wanted)
    {
        if (conv == null) return null;
        var set = new HashSet<ItemTypeInfo>();
        bool anyRecipe = false;
        foreach (RecipeTable.Recipe r in conv.GetAllRecipes())
        {
            if (r == null || r.m_InputItems == null || r.m_OutputItems == null) continue;
            anyRecipe = true;
            bool useful = wanted == null;
            if (!useful)
                foreach (RecipeTable.Recipe.ItemSpec o in r.m_OutputItems)
                    if (o != null && wanted.Contains(o.m_Item)) { useful = true; break; }
            if (!useful) continue;
            foreach (RecipeTable.Recipe.ItemSpec i in r.m_InputItems)
                if (i != null) set.Add(i.m_Item);
        }
        return anyRecipe ? set : null;
    }

    static bool FirstVisit(ItemListRequest req, ModuleItemHolder.Stack entry, ModuleItemHolder.Stack prev, bool oncePerContext)
    {
        if (!TrackSearch(req)) return true;
        int ctx = ContextOf(CurrentPipe(req));
        HashSet<Visit> seen;
        if (!s_Seen.TryGetValue(ctx, out seen)) { seen = new HashSet<Visit>(); s_Seen[ctx] = seen; }
        bool first = oncePerContext ? seen.Add(new Visit(entry.myHolder, null)) : seen.Add(new Visit(entry, prev));
        if (first) s_ThisSearch++;
        return first;
    }

    // 1.1.1-dev: the game creates a NEW pipe object every time a route passes a filter block or a
    // factory (ItemListRequest.PushFilter / PushConverter), so after the first filter almost every
    // route had its own pipe and 1.1.0-dev skipped almost nothing (575,433 expansions, 3,648
    // skipped in 30 s). The key is now the route's context: the sequence of filter blocks
    // (ItemPipeFilter.m_Filter) and factories (ItemPipeConverter.m_Converter) it went through.
    // Same conveyor, same previous stack, same filters and factories = the same work.
    static readonly Dictionary<object, int> s_PipeCtx = new Dictionary<object, int>(new RefEq());
    static readonly Dictionary<CtxKey, int> s_CtxIds = new Dictionary<CtxKey, int>();

    struct CtxKey : IEquatable<CtxKey>
    {
        readonly object m_Src; readonly int m_Parent;
        public CtxKey(object src, int parent) { m_Src = src; m_Parent = parent; }
        public bool Equals(CtxKey o) { return ReferenceEquals(m_Src, o.m_Src) && m_Parent == o.m_Parent; }
        public override bool Equals(object o) { return o is CtxKey && Equals((CtxKey)o); }
        public override int GetHashCode() { return RuntimeHelpers.GetHashCode(m_Src) * 397 ^ m_Parent; }
    }
    static readonly Dictionary<Type, FieldInfo> s_SourceField = new Dictionary<Type, FieldInfo>();
    static readonly FieldInfo s_Parent = typeof(ItemPipe).GetField("m_Parent", Any);

    static int ContextOf(object pipe)
    {
        if (pipe == null) return 0;
        int ctx;
        if (s_PipeCtx.TryGetValue(pipe, out ctx)) return ctx;
        object parent = s_Parent != null ? s_Parent.GetValue(pipe) : null;
        int parentCtx = parent != null ? ContextOf(parent) : 0;
        bool converter;
        object src = SourceOf(pipe, out converter);
        if (src == null) ctx = parentCtx;
        else
        {
            // The whole chain counts. 1.1.2-dev restarted the context at each factory: searches
            // fell to 1,632 expansions and nothing was crafted any more. The game keeps one pipe
            // tree per route, and a factory reached through another factory needs its own subtree
            // under that route, or the route can build nothing (DetermineBuildableTypes).
            var key = new CtxKey(src, parentCtx);
            if (!s_CtxIds.TryGetValue(key, out ctx)) { ctx = s_CtxIds.Count + 1; s_CtxIds[key] = ctx; }
        }
        s_PipeCtx[pipe] = ctx;
        return ctx;
    }

    // The filter block or factory behind a pipe (null for the root pipe).
    static object SourceOf(object pipe, out bool converter)
    {
        Type t = pipe.GetType();
        FieldInfo f;
        if (!s_SourceField.TryGetValue(t, out f))
        {
            f = t.GetField("m_Filter", Any) ?? t.GetField("m_Converter", Any);
            s_SourceField[t] = f;
        }
        converter = f != null && f.Name == "m_Converter";
        return f != null ? f.GetValue(pipe) : null;
    }

    // (entry, prev) compared by reference (no hash-only key, so no false "already visited").
    struct Visit : IEquatable<Visit>
    {
        readonly object m_Entry, m_Prev;
        public Visit(object entry, object prev) { m_Entry = entry; m_Prev = prev; }
        public bool Equals(Visit o) { return ReferenceEquals(m_Entry, o.m_Entry) && ReferenceEquals(m_Prev, o.m_Prev); }
        public override bool Equals(object o) { return o is Visit && Equals((Visit)o); }
        public override int GetHashCode()
        {
            return RuntimeHelpers.GetHashCode(m_Entry) * 397 ^ (m_Prev != null ? RuntimeHelpers.GetHashCode(m_Prev) : 0);
        }
    }

    public void HandleSearchRequest() { Inner.HandleSearchRequest(); }
    public bool WantsToKnowAboutSearchRequest() { return Inner.WantsToKnowAboutSearchRequest(); }
    public void HandleCollectItems(ItemSearchCollector collector, bool processed) { Inner.HandleCollectItems(collector, processed); }

    // Wrap the handler of every item holder of a tech (blocks set theirs once, when pooled).
    public static int WrapAll(Tank tech)
    {
        int wrapped = 0;
        foreach (ModuleItemHolder h in tech.blockman.IterateBlockComponents<ModuleItemHolder>())
        {
            if (h == null || h.ItemRequestHandler == null || h.ItemRequestHandler is DedupSearchHandler) continue;
            h.ItemRequestHandler = new DedupSearchHandler(h.ItemRequestHandler);
            wrapped++;
        }
        return wrapped;
    }
}
