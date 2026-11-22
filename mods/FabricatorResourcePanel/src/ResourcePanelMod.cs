// FabricatorResourcePanel (0.2.0-dev: lines read have / need, with the resource icon on the left): in a fabricator's "FABRICATION DE BLOC" screen (and a component
// factory's recipe screen), the selected item's description also lists every BASE resource one
// craft needs, how many the base holds, and whether that's enough.
//
// How (from the game's IL, UIItemRecipeSelect):
//  - the open menu belongs to ModuleItemConsume.s_MenuController; the screen is the active
//    UIItemRecipeSelect whose m_Consume is that machine;
//  - GetSelectedItem() is the selected item, m_RecipesWeCanMake[item] its recipe;
//  - OnSelectionChanged writes GetItemDescriptionString(item) into m_SelectedItemDescription
//    (Text) or m_SelectedItemDescriptionTMP. We write that same string plus our list, which keeps
//    the game's own box, font and scrolling.
// Needs: each input is taken from what the base holds first (silos, belts, machines); only what's
// missing is expanded through the machine on the same tech that makes it, down to raw chunks
// (ChunkCategory Raw) or items nothing on the base makes.
// No Harmony. C# 5 only (the compiler built into Windows).

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

namespace FabricatorResourcePanel
{
    public class ResourcePanelMod : ModBase
    {
        public const string Version = "__MOD_VERSION__";
        public const string Tag = "[FabricatorResourcePanel] ";
        const float RefreshSeconds = 0.5f;
        const string Marker = "\n\n<b>Base resources</b>";

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly FieldInfo s_MenuController = typeof(ModuleItemConsume).GetField("s_MenuController", Any);
        static readonly FieldInfo s_Consume = typeof(UIItemRecipeSelect).GetField("m_Consume", Any);
        static readonly FieldInfo s_Recipes = typeof(UIItemRecipeSelect).GetField("m_RecipesWeCanMake", Any);
        static readonly FieldInfo s_DescText = typeof(UIItemRecipeSelect).GetField("m_SelectedItemDescription", Any);
        static readonly FieldInfo s_DescTmp = typeof(UIItemRecipeSelect).GetField("m_SelectedItemDescriptionTMP", Any);
        static readonly MethodInfo s_DescString = typeof(UIItemRecipeSelect).GetMethod("GetItemDescriptionString", Any);

        float m_NextRefresh, m_NextFind;
        UIItemRecipeSelect m_Screen;
        int m_Errors;

        public override void Init()
        {
            Debug.Log(Tag + "v" + Version + " loaded.");
        }

        public override void DeInit()
        {
            m_Screen = null;
            ClearIcons();
            Debug.Log(Tag + "v" + Version + " unloaded.");
        }

        public override void Update()
        {
            if (Time.unscaledTime < m_NextRefresh) return;
            m_NextRefresh = Time.unscaledTime + RefreshSeconds;
            try { Refresh(); }
            catch (Exception e)
            {
                if (m_Errors++ < 5) Debug.LogError(Tag + "refresh: " + e);
            }
        }

        void Refresh()
        {
            ModuleItemConsume machine = s_MenuController != null ? s_MenuController.GetValue(null) as ModuleItemConsume : null;
            if (machine == null) { m_Screen = null; HideIcons(); return; }

            if (m_Screen == null || !m_Screen.gameObject.activeInHierarchy || s_Consume.GetValue(m_Screen) != machine)
            {
                m_Screen = null;
                if (Time.unscaledTime < m_NextFind) return;
                m_NextFind = Time.unscaledTime + 1f;
                foreach (UIItemRecipeSelect s in UnityEngine.Object.FindObjectsOfType<UIItemRecipeSelect>())
                    if (s != null && s.gameObject.activeInHierarchy && s_Consume.GetValue(s) == machine) { m_Screen = s; break; }
                if (m_Screen == null) return;
            }

            ItemTypeInfo item = m_Screen.GetSelectedItem();
            if (item == null) return;
            RecipeTable.Recipe recipe = RecipeFor(m_Screen, item);
            if (recipe == null) return;
            Tank tech = machine.block != null ? machine.block.tank : null;
            if (tech == null) return;

            string desc = s_DescString != null ? s_DescString.Invoke(m_Screen, new object[] { item }) as string : null;
            Text uiText = s_DescText != null ? s_DescText.GetValue(m_Screen) as Text : null;
            string head = (desc ?? "") + Marker;
            string indent = uiText != null ? IconIndent(uiText) : "";
            m_Rows.Clear();
            string text = head + BuildList(recipe, tech, machine, indent, head.Length);

            if (uiText != null)
            {
                if (uiText.text != text)   // only when changed: don't make the UI rebuild its layout
                {
                    uiText.text = text;
                    Canvas.ForceUpdateCanvases();   // so the line positions below are the new ones
                }
                PlaceIcons(uiText);
                return;
            }
            // TextMeshPro description (what the fabricator screen uses)
            TMP_Text tmp = s_DescTmp != null ? s_DescTmp.GetValue(m_Screen) as TMP_Text : null;
            if (tmp == null) return;
            m_Rows.Clear();
            // TMP ignored <space=...> in the game's version (1st test): non-breaking spaces make the gap
            text = head + BuildList(recipe, tech, machine, new string((char)160, 7), head.Length);
            if (tmp.text != text)
            {
                tmp.text = text;
                tmp.ForceMeshUpdate();   // so the line positions below are the new ones
            }
            PlaceIconsTmp(tmp);
        }

        // TMP: characterInfo[i].index is the position in the source string (tags included), so the
        // first visible character at or after a row's start gives the row's line.
        void PlaceIconsTmp(TMP_Text t)
        {
            if (m_IconOwnerTmp != t) { ClearIcons(); m_IconOwnerTmp = t; m_IconOwner = null; }
            TMP_TextInfo info = t.textInfo;
            Rect rect = t.rectTransform.rect;
            ManUI ui = Singleton.Manager<ManUI>.inst;
            int used = 0;
            if (info != null && info.characterCount > 0 && ui != null)
            {
                foreach (Row row in m_Rows)
                {
                    int line = -1;
                    for (int i = 0; i < info.characterCount; i++)
                        if (info.characterInfo[i].index >= row.CharIndex) { line = info.characterInfo[i].lineNumber; break; }
                    if (line < 0 || line >= info.lineCount) continue;
                    Sprite sprite = null;
                    try { sprite = ui.GetSprite(row.Item); } catch { }
                    if (sprite == null) continue;
                    TMP_LineInfo li = info.lineInfo[line];
                    float h = li.ascender - li.descender;
                    float size = h * 1.15f;
                    Image img = IconAt(used++, t.rectTransform);
                    RectTransform rt = img.rectTransform;
                    rt.sizeDelta = new Vector2(size, size);
                    rt.localPosition = new Vector3(rect.xMin, li.ascender + (size - h) * 0.5f, 0f);
                    img.sprite = sprite;
                    if (!img.gameObject.activeSelf) img.gameObject.SetActive(true);
                }
            }
            for (int i = used; i < m_Icons.Count; i++)
                if (m_Icons[i] != null && m_Icons[i].gameObject.activeSelf) m_Icons[i].gameObject.SetActive(false);
        }
        TMP_Text m_IconOwnerTmp;

        // ---------------------------------------------------------------- icons
        // Each resource line starts with spaces; an Image child of the description Text sits in that
        // gap, placed from the text generator's line positions (so it scrolls with the text).
        struct Row { public int CharIndex; public ItemTypeInfo Item; }
        readonly List<Row> m_Rows = new List<Row>();
        readonly List<Image> m_Icons = new List<Image>();
        Text m_IconOwner;

        static string IconIndent(Text t)
        {
            // a space is roughly 0.28 em in the game's font; the icon is one line high (~1.2 em) plus a gap
            int n = Mathf.CeilToInt(1.45f / 0.28f);
            return new string(' ', n);
        }

        void PlaceIcons(Text t)
        {
            if (m_IconOwner != t) { ClearIcons(); m_IconOwner = t; m_IconOwnerTmp = null; }
            TextGenerator gen = t.cachedTextGenerator;
            IList<UILineInfo> lines = gen != null ? gen.lines : null;
            float ppu = t.pixelsPerUnit > 0f ? t.pixelsPerUnit : 1f;
            Rect rect = t.rectTransform.rect;
            ManUI ui = Singleton.Manager<ManUI>.inst;
            int used = 0;
            if (lines != null && lines.Count > 0 && ui != null)
            {
                foreach (Row row in m_Rows)
                {
                    int li = -1;
                    for (int i = 0; i < lines.Count; i++)
                        if (lines[i].startCharIdx <= row.CharIndex) li = i; else break;
                    if (li < 0) continue;
                    Sprite sprite = null;
                    try { sprite = ui.GetSprite(row.Item); } catch { }
                    if (sprite == null) continue;
                    Image img = IconAt(used++, t.rectTransform);
                    float h = lines[li].height / ppu;
                    float size = h * 1.15f;
                    RectTransform rt = img.rectTransform;
                    rt.sizeDelta = new Vector2(size, size);
                    rt.localPosition = new Vector3(rect.xMin, lines[li].topY / ppu + (size - h) * 0.5f, 0f);
                    img.sprite = sprite;
                    if (!img.gameObject.activeSelf) img.gameObject.SetActive(true);
                }
            }
            for (int i = used; i < m_Icons.Count; i++)
                if (m_Icons[i] != null && m_Icons[i].gameObject.activeSelf) m_Icons[i].gameObject.SetActive(false);
        }

        Image IconAt(int i, RectTransform parent)
        {
            while (m_Icons.Count <= i)
            {
                var go = new GameObject("ResourcePanelIcon", typeof(RectTransform));
                go.transform.SetParent(parent, false);
                var img = go.AddComponent<Image>();
                img.preserveAspect = true;
                img.raycastTarget = false;
                RectTransform rt = img.rectTransform;
                rt.anchorMin = rt.anchorMax = parent.pivot;
                rt.pivot = new Vector2(0f, 1f);
                m_Icons.Add(img);
            }
            return m_Icons[i];
        }

        void HideIcons()
        {
            foreach (Image img in m_Icons)
                if (img != null && img.gameObject.activeSelf) img.gameObject.SetActive(false);
        }

        void ClearIcons()
        {
            foreach (Image img in m_Icons)
                if (img != null) UnityEngine.Object.Destroy(img.gameObject);
            m_Icons.Clear();
        }

        static RecipeTable.Recipe RecipeFor(UIItemRecipeSelect screen, ItemTypeInfo item)
        {
            var dict = s_Recipes != null ? s_Recipes.GetValue(screen) as System.Collections.IDictionary : null;
            if (dict != null && dict.Contains(item)) return dict[item] as RecipeTable.Recipe;
            ModuleItemConsume c = s_Consume.GetValue(screen) as ModuleItemConsume;
            return c != null ? c.GetRecipeProducing(item) : null;
        }

        // ---------------------------------------------------------------- needs
        readonly Dictionary<ItemTypeInfo, int> m_Stock = new Dictionary<ItemTypeInfo, int>();
        readonly Dictionary<ItemTypeInfo, int> m_Left = new Dictionary<ItemTypeInfo, int>();
        readonly Dictionary<ItemTypeInfo, int> m_RawNeed = new Dictionary<ItemTypeInfo, int>();
        readonly Dictionary<ItemTypeInfo, int> m_Missing = new Dictionary<ItemTypeInfo, int>();
        readonly List<ItemTypeInfo> m_Order = new List<ItemTypeInfo>();
        readonly List<ModuleItemConsume> m_Makers = new List<ModuleItemConsume>();

        // rows' character positions are recorded in m_Rows, offset by `offset` (where the list starts)
        string BuildList(RecipeTable.Recipe recipe, Tank tech, ModuleItemConsume crafter, string indent, int offset)
        {
            CountStock(tech);
            m_Left.Clear();
            foreach (KeyValuePair<ItemTypeInfo, int> kv in m_Stock) m_Left[kv.Key] = kv.Value;
            m_RawNeed.Clear(); m_Missing.Clear(); m_Order.Clear(); m_Makers.Clear();
            foreach (ModuleItemConsume f in tech.blockman.IterateBlockComponents<ModuleItemConsume>())
                if (f != null && f != crafter) m_Makers.Add(f);

            if (recipe.m_InputItems != null)
                foreach (RecipeTable.Recipe.ItemSpec spec in recipe.m_InputItems)
                    if (spec != null && spec.m_Item != null) Need(spec.m_Item, Math.Max(1, spec.m_Quantity), 0);

            var sb = new StringBuilder(" (one craft)");
            bool enough = true;
            foreach (ItemTypeInfo t in m_Order)
            {
                int need = m_RawNeed[t];
                int have;
                m_Stock.TryGetValue(t, out have);
                bool ok = have >= need;
                if (!ok) enough = false;
                sb.Append('\n');
                m_Rows.Add(new Row { CharIndex = offset + sb.Length, Item = t });
                sb.Append(indent).Append("<size=85%><color=").Append(ok ? "#3CB043" : "#E0302A").Append('>')
                  .Append(Name(t)).Append(": ").Append(have).Append(" / ").Append(need);
                if (!ok) sb.Append("  (missing ").Append(need - have).Append(')');
                sb.Append("</color></size>");
            }
            foreach (KeyValuePair<ItemTypeInfo, int> kv in m_Missing)
            {
                enough = false;
                sb.Append('\n');
                m_Rows.Add(new Row { CharIndex = offset + sb.Length, Item = kv.Key });
                sb.Append(indent).Append("<size=85%><color=#E0302A>").Append(Name(kv.Key)).Append(": 0 / ").Append(kv.Value)
                  .Append("  (nothing on the base makes it)</color></size>");
            }
            if (m_Order.Count == 0 && m_Missing.Count == 0) sb.Append("\nAll inputs are already on the base.");
            sb.Append(enough ? "\n<color=#3CB043><b>Enough on the base.</b></color>" : "\n<color=#E0302A><b>Not enough on the base.</b></color>");
            return sb.ToString();
        }

        // Take `count` of `t` from stock; expand what's missing through its maker on the base.
        void Need(ItemTypeInfo t, int count, int depth)
        {
            int left;
            m_Left.TryGetValue(t, out left);
            int fromStock = Math.Min(left, count);
            if (fromStock > 0) m_Left[t] = left - fromStock;
            int rest = count - fromStock;

            if (IsRaw(t) || depth > 8)
            {
                AddRaw(t, count);   // raw: show the full need against the full stock
                return;
            }
            if (rest == 0) return;

            RecipeTable.Recipe r = null;
            foreach (ModuleItemConsume f in m_Makers)
            {
                if (!f.ConvertsToType(t)) continue;
                r = f.GetRecipeProducing(t);
                if (r != null) break;
            }
            if (r == null || r.m_InputItems == null)
            {
                int m;
                m_Missing.TryGetValue(t, out m);
                m_Missing[t] = m + rest;
                return;
            }
            int perCraft = 1;
            if (r.m_OutputItems != null)
                foreach (RecipeTable.Recipe.ItemSpec o in r.m_OutputItems)
                    if (o != null && o.m_Item == t) { perCraft = Math.Max(1, o.m_Quantity); break; }
            int crafts = (rest + perCraft - 1) / perCraft;
            foreach (RecipeTable.Recipe.ItemSpec spec in r.m_InputItems)
                if (spec != null && spec.m_Item != null) Need(spec.m_Item, Math.Max(1, spec.m_Quantity) * crafts, depth + 1);
        }

        void AddRaw(ItemTypeInfo t, int count)
        {
            int n;
            if (!m_RawNeed.TryGetValue(t, out n)) m_Order.Add(t);
            m_RawNeed[t] = n + count;
        }

        void CountStock(Tank tech)
        {
            m_Stock.Clear();
            foreach (ModuleItemHolder h in tech.blockman.IterateBlockComponents<ModuleItemHolder>())
            {
                if (h == null) continue;
                foreach (ModuleItemHolder.Stack s in h.Stacks)
                {
                    if (s == null || s.items == null) continue;
                    foreach (Visible v in s.items)
                    {
                        if (v == null || v.m_ItemType == null) continue;
                        int n;
                        m_Stock.TryGetValue(v.m_ItemType, out n);
                        m_Stock[v.m_ItemType] = n + 1;
                    }
                }
            }
        }

        static bool IsRaw(ItemTypeInfo t)
        {
            if (t.ObjectType != ObjectTypes.Chunk) return false;
            ManSpawn spawn = Singleton.Manager<ManSpawn>.inst;
            if (spawn == null || spawn.VisibleTypeInfo == null) return false;
            return spawn.VisibleTypeInfo.IsDescriptorFlag(t.GetHashCode(), typeof(ChunkCategory), (int)ChunkCategory.Raw);
        }

        static string Name(ItemTypeInfo t)
        {
            try { return StringLookup.GetItemName(t); } catch { return t.ToString(); }
        }
    }
}
