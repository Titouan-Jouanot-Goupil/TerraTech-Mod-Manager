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
// within a given item pipe, and answers "nothing here" (ItemSearchAvailableItems.None) to any
// later arrival. The search is breadth-first, so the first arrival is the shortest route.
// The item pipe is part of the key: passing through a converter (a factory that must make
// the item first) starts a new pipe, so that recursion still works.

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
    static readonly Dictionary<object, HashSet<Visit>> s_Seen = new Dictionary<object, HashSet<Visit>>(new RefEq());
    static readonly object s_NoPipe = new object();

    class RefEq : IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
    }

    public void HandleExpandSearch(ItemSearcher builder, ModuleItemHolder.Stack entryStack, ModuleItemHolder.Stack prevStack, out ItemSearchAvailableItems availItems)
    {
        if (Enabled && entryStack != null && FirstVisit(builder as ItemListRequest, entryStack, prevStack))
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

    static bool FirstVisit(ItemListRequest req, ModuleItemHolder.Stack entry, ModuleItemHolder.Stack prev)
    {
        if (req == null || s_RequestId == null || s_CurNode == null) return true;
        int id = (int)s_RequestId.GetValue(null);
        if (id != s_LastId || !ReferenceEquals(req, s_LastRequest))
        {
            s_Seen.Clear();
            s_LastId = id;
            s_LastRequest = req;
        }
        object pipe = null;
        object node = s_CurNode.GetValue(req);
        if (node != null)
        {
            if (s_NodePipe == null) s_NodePipe = node.GetType().GetField("itemPipe", Any);
            if (s_NodePipe != null) pipe = s_NodePipe.GetValue(node);
        }
        if (pipe == null) pipe = s_NoPipe;
        HashSet<Visit> seen;
        if (!s_Seen.TryGetValue(pipe, out seen)) { seen = new HashSet<Visit>(); s_Seen[pipe] = seen; }
        return seen.Add(new Visit(entry, prev));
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
