# FabricatorResourcePanel (release 1.0.0, 2026-11-22)

In a fabricator's "FABRICATION DE BLOC" screen (and a component factory's recipe screen), the selected item's
description also lists the base resources one craft needs, how many the base holds, and whether that's enough.

- Finds the open screen: `ModuleItemConsume.s_MenuController` is the machine whose menu is open; the active
  `UIItemRecipeSelect` with that `m_Consume` is its screen. Selected item: `GetSelectedItem()`; recipe:
  `m_RecipesWeCanMake[item]`.
- 0.2.0-dev: each line reads "Name: have / need" at 85% size, with the resource icon (`ManUI.GetSprite`) on the left:
  the line starts with 7 non-breaking spaces (TMP in this game ignores `<space=>`), and an Image child of the
  description text is placed from `textInfo` line positions (`characterInfo[i].index` maps back to the string).
- Writes `GetItemDescriptionString(item)` plus the list into the game's own description text, every 0.5 s, only when it
  changed (keeps the scroll position).
- Needs: inputs are taken from base stock first (all item holders of the tech); what's missing is expanded through
  the machine on the same tech that makes it, down to raw chunks (`ChunkCategory.Raw`). Raw lines show the full need vs
  the full stock. Items nothing on the base makes are listed as missing.
- No Harmony. Compiles against `UnityEngine.UI.dll` (added to `code_references` in modmanager.json).
