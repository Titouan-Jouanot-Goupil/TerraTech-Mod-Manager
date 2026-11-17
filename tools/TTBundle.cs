// Writes the "<Mod>_bundle" file TerraTech needs next to a code mod's DLL, without Unity.
//
// TerraTech only loads a local mod (LocalMods/<Mod>/) if it has an asset bundle whose
// "Contents.asset" is a ModContents object. A code-only mod needs nothing else in it.
// The bundle holds 3 objects: the AssetBundle header, a MonoScript naming ModContents,
// and the ModContents MonoBehaviour (ModName set, empty lists).
//
// The exact Unity type trees for AssetBundle, MonoScript and the MonoBehaviour base fields
// are copied from one of the game's own bundles at build time, so they always match the
// game's Unity version. Nothing from the game is redistributed: the output only contains
// type descriptions and our own values.
//
// Loaded by ModManager.ps1 with Add-Type (no .exe, so Windows app control does not block it).
// Format notes: docs/modding-terratech.md, "Building the asset bundle without Unity".

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

public static class TTBundle
{
    // ------------------------------------------------------------------ public entry point
    public static void Build(string templateBundlePath, string outPath, string modName)
    {
        Template t = ReadTemplate(templateBundlePath);
        byte[] serialized = WriteSerializedFile(t, modName);
        string cab = "CAB-" + Md5Hex("TTBundle/" + modName);
        File.WriteAllBytes(outPath, WriteUnityFS(t.UnityVersion, cab, serialized));
    }

    // ------------------------------------------------------------------ type tree model
    class Node
    {
        public ushort Version = 1;
        public byte Level;
        public byte TypeFlags;
        public string Type; public uint TypeCommon = uint.MaxValue;   // common-string offset, or MaxValue = local string
        public string Name; public uint NameCommon = uint.MaxValue;
        public int ByteSize;
        public int Meta;
    }

    class TypeEntry
    {
        public int ClassId;
        public byte[] OldTypeHash;
        public List<Node> Nodes;
    }

    class Template
    {
        public string UnityVersion;
        public int Platform;
        public TypeEntry AssetBundle, MonoScript, MonoBehaviour;
    }

    // ------------------------------------------------------------------ reading the game's bundle
    static uint BE32(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }
    static long BE64(byte[] b, int o) { return ((long)BE32(b, o) << 32) | BE32(b, o + 4); }

    static string CStr(byte[] b, ref int o)
    {
        int s = o; while (b[o] != 0) o++;
        string r = Encoding.ASCII.GetString(b, s, o - s); o++; return r;
    }

    static byte[] Lz4(byte[] src, int outLen)
    {
        byte[] dst = new byte[outLen]; int si = 0, di = 0;
        while (si < src.Length)
        {
            int token = src[si++]; int lit = token >> 4;
            if (lit == 15) { int x; do { x = src[si++]; lit += x; } while (x == 255); }
            Array.Copy(src, si, dst, di, lit); si += lit; di += lit;
            if (si >= src.Length) break;
            int off = src[si] | src[si + 1] << 8; si += 2;
            int ml = token & 15;
            if (ml == 15) { int x; do { x = src[si++]; ml += x; } while (x == 255); }
            ml += 4;
            for (int i = 0; i < ml; i++) { dst[di] = dst[di - off]; di++; }
        }
        return dst;
    }

    static byte[] Decompress(byte[] data, int compression, int outLen)
    {
        if (compression == 0) return data;
        if (compression == 2 || compression == 3) return Lz4(data, outLen);
        throw new Exception("template bundle uses compression type " + compression + " (only none/LZ4 supported)");
    }

    static Template ReadTemplate(string path)
    {
        byte[] f = File.ReadAllBytes(path);
        if (Encoding.ASCII.GetString(f, 0, 7) != "UnityFS") throw new Exception(path + " is not a UnityFS bundle");
        int o = 8; uint ver = BE32(f, o); o += 4;
        CStr(f, ref o); string unityVersion = CStr(f, ref o);
        o += 8; // total size
        uint ciSize = BE32(f, o), uiSize = BE32(f, o + 4), flags = BE32(f, o + 8); o += 12;
        if (ver >= 7) o = (o + 15) & ~15;
        bool infoAtEnd = (flags & 0x80) != 0;
        byte[] ci = new byte[ciSize];
        Array.Copy(f, infoAtEnd ? f.Length - (int)ciSize : o, ci, 0, (int)ciSize);
        int dataPos = infoAtEnd ? o : o + (int)ciSize;
        byte[] info = Decompress(ci, (int)(flags & 0x3f), (int)uiSize);

        int p = 16; int blockCount = (int)BE32(info, p); p += 4;
        var ms = new MemoryStream();
        for (int i = 0; i < blockCount; i++)
        {
            int usize = (int)BE32(info, p), csize = (int)BE32(info, p + 4), bflags = info[p + 8] << 8 | info[p + 9]; p += 10;
            byte[] c = new byte[csize]; Array.Copy(f, dataPos, c, 0, csize); dataPos += csize;
            byte[] d = Decompress(c, bflags & 0x3f, usize); ms.Write(d, 0, d.Length);
        }
        byte[] data = ms.ToArray();
        int nodeCount = (int)BE32(info, p); p += 4;
        for (int i = 0; i < nodeCount; i++)
        {
            long off = BE64(info, p); p += 16; uint nflags = BE32(info, p); p += 4; CStr(info, ref p);
            if ((nflags & 4) != 0)
            {
                Template t = ReadSerializedTypes(data, (int)off);
                if (t != null) return t;
            }
        }
        throw new Exception("no usable type trees (AssetBundle, MonoScript, MonoBehaviour) in " + path);
    }

    static Template ReadSerializedTypes(byte[] b, int baseOff)
    {
        uint ver = BE32(b, baseOff + 8);
        if (ver != 17) throw new Exception("template serialized file version " + ver + " (expected 17, Unity 2018.4)");
        if (b[baseOff + 16] != 0) throw new Exception("template is big-endian");
        int o = baseOff + 20;
        var t = new Template();
        t.UnityVersion = CStr(b, ref o);
        t.Platform = BitConverter.ToInt32(b, o); o += 4;
        if (b[o++] == 0) return null; // no type trees
        int typeCount = BitConverter.ToInt32(b, o); o += 4;
        for (int i = 0; i < typeCount; i++)
        {
            var te = new TypeEntry();
            te.ClassId = BitConverter.ToInt32(b, o); o += 4;
            o += 1 + 2; // stripped, script type index
            if (te.ClassId == 114) o += 16; // script id
            te.OldTypeHash = new byte[16]; Array.Copy(b, o, te.OldTypeHash, 0, 16); o += 16;
            int n = BitConverter.ToInt32(b, o), sbs = BitConverter.ToInt32(b, o + 4); o += 8;
            int strStart = o + n * 24;
            te.Nodes = new List<Node>();
            for (int k = 0; k < n; k++)
            {
                int q = o + k * 24;
                var nd = new Node();
                nd.Version = BitConverter.ToUInt16(b, q); nd.Level = b[q + 2]; nd.TypeFlags = b[q + 3];
                uint ts = BitConverter.ToUInt32(b, q + 4), ns = BitConverter.ToUInt32(b, q + 8);
                if ((ts & 0x80000000) != 0) nd.TypeCommon = ts; else { int so = strStart + (int)ts; nd.Type = CStr(b, ref so); }
                if ((ns & 0x80000000) != 0) nd.NameCommon = ns; else { int so = strStart + (int)ns; nd.Name = CStr(b, ref so); }
                nd.ByteSize = BitConverter.ToInt32(b, q + 12); nd.Meta = BitConverter.ToInt32(b, q + 20);
                te.Nodes.Add(nd);
            }
            o = strStart + sbs;
            if (te.ClassId == 142 && t.AssetBundle == null) t.AssetBundle = te;
            if (te.ClassId == 115 && t.MonoScript == null) t.MonoScript = te;
            if (te.ClassId == 114 && t.MonoBehaviour == null) t.MonoBehaviour = te;
        }
        if (t.AssetBundle == null || t.MonoScript == null || t.MonoBehaviour == null) return null;
        return t;
    }

    // ------------------------------------------------------------------ ModContents type tree
    static Node N(int level, string type, string name, int size, int meta, bool isArray)
    {
        var n = new Node(); n.Level = (byte)level; n.Type = type; n.Name = name; n.ByteSize = size; n.Meta = meta;
        n.TypeFlags = (byte)(isArray ? 1 : 0); return n;
    }

    static void AddString(List<Node> l, int level, string name)
    {
        l.Add(N(level, "string", name, -1, 0x8000, false));
        l.Add(N(level + 1, "Array", "Array", -1, 0x4001, true));
        l.Add(N(level + 2, "int", "size", 4, 0x1, false));
        l.Add(N(level + 2, "char", "data", 1, 0x1, false));
    }

    static void AddPPtrList(List<Node> l, int level, string name, string pptrType)
    {
        l.Add(N(level, "vector", name, -1, 0x0, false));
        l.Add(N(level + 1, "Array", "Array", -1, 0x0, true));
        l.Add(N(level + 2, "int", "size", 4, 0x0, false));
        l.Add(N(level + 2, pptrType, "data", 12, 0x0, false));
        l.Add(N(level + 3, "int", "m_FileID", 4, 0x800001, false));
        l.Add(N(level + 3, "SInt64", "m_PathID", 8, 0x800001, false));
    }

    // MonoBehaviour base fields (m_GameObject, m_Enabled, m_Script, m_Name) copied from the
    // game, then ModContents' serialized fields. ModContents.Script (a plain ModBase) is not
    // serialized by Unity; the game finds the ModBase class by scanning the mod's DLL.
    static List<Node> ModContentsTree(TypeEntry mb)
    {
        var l = new List<Node>();
        l.Add(mb.Nodes[0]);
        for (int i = 1; i < mb.Nodes.Count; i++)
        {
            if (mb.Nodes[i].Level == 1 && l.Count > 1 && LevelOneCount(l) == 4) break; // stop after the 4 base fields
            l.Add(mb.Nodes[i]);
        }
        if (LevelOneCount(l) != 4) throw new Exception("unexpected MonoBehaviour base layout in template");
        AddString(l, 1, "ModName");
        l.Add(N(1, "PublishedFileId_t", "m_WorkshopId", 8, 0x0, false));
        l.Add(N(2, "UInt64", "m_PublishedFileId", 8, 0x0, false));
        AddPPtrList(l, 1, "m_Skins", "PPtr<$ModdedSkinDefinition>");
        AddPPtrList(l, 1, "m_Corps", "PPtr<$ModdedCorpDefinition>");
        AddPPtrList(l, 1, "m_Blocks", "PPtr<$ModdedBlockDefinition>");
        AddPPtrList(l, 1, "m_AdditionalAssets", "PPtr<Object>");
        return l;
    }

    static int LevelOneCount(List<Node> l)
    {
        int c = 0; foreach (var n in l) if (n.Level == 1) c++; return c;
    }

    // ------------------------------------------------------------------ writing
    class Writer
    {
        public MemoryStream S = new MemoryStream();
        public int Pos { get { return (int)S.Position; } }
        public void U8(int v) { S.WriteByte((byte)v); }
        public void I16(int v) { Bytes(BitConverter.GetBytes((short)v)); }
        public void U16(int v) { Bytes(BitConverter.GetBytes((ushort)v)); }
        public void I32(int v) { Bytes(BitConverter.GetBytes(v)); }
        public void U32(uint v) { Bytes(BitConverter.GetBytes(v)); }
        public void I64(long v) { Bytes(BitConverter.GetBytes(v)); }
        public void Bytes(byte[] b) { S.Write(b, 0, b.Length); }
        public void CStr(string s) { Bytes(Encoding.ASCII.GetBytes(s)); U8(0); }
        public void Align(int n) { while (S.Position % n != 0) U8(0); }
        // Unity string: int32 length, bytes, align to 4
        public void UStr(string s) { byte[] b = Encoding.UTF8.GetBytes(s); I32(b.Length); Bytes(b); Align(4); }
        public void PPtr(int file, long path) { I32(file); I64(path); }
        public void BE32(uint v) { U8((int)(v >> 24)); U8((int)(v >> 16)); U8((int)(v >> 8)); U8((int)v); }
        public void BE64(long v) { BE32((uint)(v >> 32)); BE32((uint)v); }
        public void BE16(int v) { U8(v >> 8); U8(v); }
        public byte[] ToArray() { return S.ToArray(); }
    }

    static void WriteTypeTree(Writer w, List<Node> nodes)
    {
        var strings = new MemoryStream();
        var offsets = new Dictionary<string, uint>();
        Func<string, uint> local = delegate (string s)
        {
            uint off;
            if (!offsets.TryGetValue(s, out off))
            {
                off = (uint)strings.Length; offsets[s] = off;
                byte[] b = Encoding.ASCII.GetBytes(s); strings.Write(b, 0, b.Length); strings.WriteByte(0);
            }
            return off;
        };
        var typeOffs = new uint[nodes.Count]; var nameOffs = new uint[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            typeOffs[i] = nodes[i].TypeCommon != uint.MaxValue ? nodes[i].TypeCommon : local(nodes[i].Type);
            nameOffs[i] = nodes[i].NameCommon != uint.MaxValue ? nodes[i].NameCommon : local(nodes[i].Name);
        }
        w.I32(nodes.Count); w.I32((int)strings.Length);
        for (int i = 0; i < nodes.Count; i++)
        {
            Node n = nodes[i];
            w.U16(n.Version); w.U8(n.Level); w.U8(n.TypeFlags);
            w.U32(typeOffs[i]); w.U32(nameOffs[i]);
            w.I32(n.ByteSize); w.I32(i); w.I32(n.Meta);
        }
        w.Bytes(strings.ToArray());
    }

    const long PathBundle = 1, PathScript = 2, PathContents = 3;

    static byte[] WriteSerializedFile(Template t, string modName)
    {
        string bundleName = (modName + "_bundle").ToLowerInvariant();
        string containerPath = "assets/mods/" + modName.ToLowerInvariant() + "/contents.asset";
        List<Node> contentsTree = ModContentsTree(t.MonoBehaviour);
        byte[] contentsHash = Md5("ModContents/" + modName);

        // object data
        var ab = new Writer();
        ab.UStr(bundleName);
        ab.I32(2); ab.PPtr(0, PathContents); ab.PPtr(0, PathScript);            // m_PreloadTable
        ab.I32(1); ab.UStr(containerPath); ab.I32(0); ab.I32(2); ab.PPtr(0, PathContents); // m_Container
        ab.I32(0); ab.I32(0); ab.PPtr(0, 0);                                    // m_MainAsset
        ab.U32(1);                                                              // m_RuntimeCompatibility
        ab.UStr(bundleName);                                                    // m_AssetBundleName
        ab.I32(0);                                                              // m_Dependencies
        ab.U8(0); ab.Align(4);                                                  // m_IsStreamedSceneAssetBundle
        ab.I32(0);                                                              // m_ExplicitDataLayout
        ab.I32(7);                                                              // m_PathFlags (load by full path, file name, file name + ext)
        ab.I32(0);                                                              // m_SceneHashes

        var ms = new Writer();
        ms.UStr("ModContents"); ms.I32(0); ms.Bytes(contentsHash);
        ms.UStr("ModContents"); ms.UStr(""); ms.UStr("Assembly-CSharp.dll");

        var mc = new Writer();
        mc.PPtr(0, 0); mc.U8(1); mc.Align(4); mc.PPtr(0, PathScript); mc.UStr("Contents");
        mc.UStr(modName); mc.I64(0);
        mc.I32(0); mc.I32(0); mc.I32(0); mc.I32(0);

        var objects = new List<object[]>   // pathID, typeIndex, data (sorted by pathID: Unity binary-searches this table)
        {
            new object[] { PathBundle, 0, ab.ToArray() },
            new object[] { PathScript, 1, ms.ToArray() },
            new object[] { PathContents, 2, mc.ToArray() },
        };

        // metadata (little-endian), positions relative to the start of the file
        var m = new Writer();
        for (int i = 0; i < 20; i++) m.U8(0); // header placeholder
        m.CStr(t.UnityVersion); m.I32(t.Platform); m.U8(1); // type trees on
        m.I32(3);
        m.I32(142); m.U8(0); m.I16(-1); m.Bytes(t.AssetBundle.OldTypeHash); WriteTypeTree(m, t.AssetBundle.Nodes);
        m.I32(115); m.U8(0); m.I16(-1); m.Bytes(t.MonoScript.OldTypeHash); WriteTypeTree(m, t.MonoScript.Nodes);
        m.I32(114); m.U8(0); m.I16(0); m.Bytes(Md5("ScriptID/ModContents")); m.Bytes(contentsHash); WriteTypeTree(m, contentsTree);

        m.I32(objects.Count);
        var starts = new List<int>(); int cursor = 0;
        foreach (var ob in objects) { starts.Add(cursor); cursor += ((byte[])ob[2]).Length; cursor = (cursor + 7) & ~7; }
        for (int i = 0; i < objects.Count; i++)
        {
            m.Align(4);
            m.I64((long)objects[i][0]); m.U32((uint)starts[i]); m.U32((uint)((byte[])objects[i][2]).Length); m.I32((int)objects[i][1]);
        }
        m.I32(1); m.I32(0); m.Align(4); m.I64(PathScript);   // script types: ModContents' MonoScript
        m.I32(0);                                           // externals
        m.CStr("");                                         // user information
        int metaEnd = m.Pos;
        int dataOffset = (metaEnd + 15) & ~15;
        if (dataOffset < 4096) dataOffset = 4096;
        while (m.Pos < dataOffset) m.U8(0);
        for (int i = 0; i < objects.Count; i++)
        {
            while (m.Pos < dataOffset + starts[i]) m.U8(0);
            m.Bytes((byte[])objects[i][2]);
        }
        byte[] file = m.ToArray();

        var h = new Writer();
        h.BE32((uint)(metaEnd - 20)); h.BE32((uint)file.Length); h.BE32(17); h.BE32((uint)dataOffset);
        h.U8(0); h.U8(0); h.U8(0); h.U8(0);
        Array.Copy(h.ToArray(), 0, file, 0, 20);
        return file;
    }

    static byte[] WriteUnityFS(string unityVersion, string cab, byte[] serialized)
    {
        var info = new Writer();
        info.Bytes(new byte[16]);                          // uncompressed data hash (unused)
        info.BE32(1); info.BE32((uint)serialized.Length); info.BE32((uint)serialized.Length); info.BE16(0);
        info.BE32(1); info.BE64(0); info.BE64(serialized.Length); info.BE32(4); info.CStr(cab);
        byte[] infoBytes = info.ToArray();

        var w = new Writer();
        w.CStr("UnityFS"); w.BE32(6); w.CStr("5.x.x"); w.CStr(unityVersion);
        int sizePos = w.Pos; w.BE64(0);
        w.BE32((uint)infoBytes.Length); w.BE32((uint)infoBytes.Length); w.BE32(0x40); // uncompressed, blocks+directory combined
        w.Bytes(infoBytes);
        w.Bytes(serialized);
        byte[] outp = w.ToArray();
        long total = outp.Length;
        for (int i = 0; i < 8; i++) outp[sizePos + i] = (byte)(total >> (56 - 8 * i));
        return outp;
    }

    // ------------------------------------------------------------------ helpers
    static byte[] Md5(string s) { using (var md5 = MD5.Create()) return md5.ComputeHash(Encoding.UTF8.GetBytes(s)); }
    static string Md5Hex(string s) { return BitConverter.ToString(Md5(s)).Replace("-", "").ToLowerInvariant(); }
}
