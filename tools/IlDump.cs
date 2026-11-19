// Tiny IL disassembler for reading game methods (no decompiler download needed).
// Usage from PowerShell: Add-Type -Path tools\IlDump.cs; [IlDump]::Dump($methodInfo)
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

public static class IlDump
{
    static Dictionary<short, OpCode> s_Ops;

    static void Init()
    {
        if (s_Ops != null) return;
        s_Ops = new Dictionary<short, OpCode>();
        foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            OpCode op = (OpCode)f.GetValue(null);
            s_Ops[op.Value] = op;
        }
    }

    public static string Dump(MethodBase m)
    {
        Init();
        var sb = new StringBuilder();
        MethodBody body = m.GetMethodBody();
        if (body == null) return "(no body)";
        byte[] il = body.GetILAsByteArray();
        Module mod = m.Module;
        Type[] targs = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
        Type[] margs = m.IsGenericMethod ? m.GetGenericArguments() : null;
        int i = 0;
        while (i < il.Length)
        {
            int at = i;
            short code = il[i++];
            if (code == 0xFE) code = (short)(0xFE00 | il[i++]);
            OpCode op;
            if (!s_Ops.TryGetValue(code, out op)) { sb.AppendLine(at.ToString("X4") + ": ??"); continue; }
            sb.Append(at.ToString("X4")).Append(": ").Append(op.Name);
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: { sbyte d = (sbyte)il[i++]; sb.Append(" -> ").Append((i + d).ToString("X4")); break; }
                case OperandType.ShortInlineI: sb.Append(' ').Append((sbyte)il[i++]); break;
                case OperandType.ShortInlineVar: sb.Append(' ').Append(il[i++]); break;
                case OperandType.InlineBrTarget: { int d = BitConverter.ToInt32(il, i); i += 4; sb.Append(" -> ").Append((i + d).ToString("X4")); break; }
                case OperandType.InlineI: sb.Append(' ').Append(BitConverter.ToInt32(il, i)); i += 4; break;
                case OperandType.InlineI8: sb.Append(' ').Append(BitConverter.ToInt64(il, i)); i += 8; break;
                case OperandType.ShortInlineR: sb.Append(' ').Append(BitConverter.ToSingle(il, i)); i += 4; break;
                case OperandType.InlineR: sb.Append(' ').Append(BitConverter.ToDouble(il, i)); i += 8; break;
                case OperandType.InlineVar: sb.Append(' ').Append(BitConverter.ToInt16(il, i)); i += 2; break;
                case OperandType.InlineString: { int t = BitConverter.ToInt32(il, i); i += 4; try { sb.Append(" \"").Append(mod.ResolveString(t)).Append('"'); } catch { sb.Append(" str?"); } break; }
                case OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, i); i += 4; int baseAt = i + 4 * n; sb.Append(" ["); for (int k = 0; k < n; k++) { sb.Append((baseAt + BitConverter.ToInt32(il, i)).ToString("X4")).Append(' '); i += 4; } sb.Append(']'); break; }
                case OperandType.InlineSig: i += 4; break;
                default:
                {
                    int t = BitConverter.ToInt32(il, i); i += 4;
                    try
                    {
                        MemberInfo mi = mod.ResolveMember(t, targs, margs);
                        string owner = mi.DeclaringType != null ? mi.DeclaringType.Name + "::" : "";
                        sb.Append(' ').Append(owner).Append(mi.Name);
                        if (mi is FieldInfo) sb.Append(" : ").Append(((FieldInfo)mi).FieldType.Name);
                    }
                    catch (Exception e) { sb.Append(" tok?").Append(t.ToString("X8")).Append(' ').Append(e.GetType().Name); }
                    break;
                }
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
