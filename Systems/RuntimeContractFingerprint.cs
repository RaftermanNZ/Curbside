using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;

namespace MedianGrassReplacement.Systems
{
    // Token-free fingerprint of one type and its nested types: attributes,
    // base type, interfaces, fields, signatures, locals, exception clauses
    // and IL, with every metadata token replaced by the name it resolves to.
    // Two compilations of the same source agree even though their module
    // version IDs differ (another store's build, for example).
    // Validation/Write-RuntimeContracts.ps1 runs this same file offline to
    // record a reviewed build, so keep it free of game and Unity types.
    internal static class RuntimeContractFingerprint
    {
        private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static;
        private static readonly OpCode[] One = new OpCode[256];
        private static readonly OpCode[] Two = new OpCode[256];
        private static readonly bool[] HasOne = new bool[256];
        private static readonly bool[] HasTwo = new bool[256];

        static RuntimeContractFingerprint()
        {
            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var op = (OpCode)field.GetValue(null);
                int value = (ushort)op.Value;
                if (op.Size == 1) { One[value & 0xff] = op; HasOne[value & 0xff] = true; }
                else { Two[value & 0xff] = op; HasTwo[value & 0xff] = true; }
            }
        }

        // First 16 hex digits of SHA-256 over the canonical text.
        internal static string Hash(Type type)
        {
            var text = new StringBuilder(4096);
            WriteType(text, type);
            using (var sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()));
                var hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++) hex.Append(digest[i].ToString("x2", CultureInfo.InvariantCulture));
                return hex.ToString();
            }
        }

        internal static string Text(Type type)
        {
            var text = new StringBuilder(4096);
            WriteType(text, type);
            return text.ToString();
        }

        private static void WriteType(StringBuilder text, Type type)
        {
            text.Append("type ").Append(Name(type)).Append(" a=").Append((int)type.Attributes)
                .Append(" base=").Append(Name(type.BaseType)).Append('\n');
            var interfaces = new List<string>();
            foreach (var item in type.GetInterfaces()) interfaces.Add(Name(item));
            interfaces.Sort(StringComparer.Ordinal);
            foreach (var item in interfaces) text.Append("implements ").Append(item).Append('\n');

            var fields = new List<FieldInfo>(type.GetFields(Declared));
            fields.Sort((a, b) => a.MetadataToken.CompareTo(b.MetadataToken));
            foreach (var field in fields)
            {
                text.Append("field ").Append(field.Name).Append(' ').Append(Name(field.FieldType))
                    .Append(" a=").Append((int)field.Attributes);
                if (field.IsLiteral) text.Append(" = ").Append(Constant(field.GetRawConstantValue()));
                text.Append('\n');
            }

            var methods = new List<KeyValuePair<string, MethodBase>>();
            foreach (var method in type.GetMethods(Declared)) methods.Add(new KeyValuePair<string, MethodBase>(Signature(method), method));
            foreach (var method in type.GetConstructors(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                methods.Add(new KeyValuePair<string, MethodBase>(Signature(method), method));
            if (type.TypeInitializer != null) methods.Add(new KeyValuePair<string, MethodBase>(Signature(type.TypeInitializer), type.TypeInitializer));
            methods.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            foreach (var pair in methods)
            {
                text.Append(pair.Key).Append('\n');
                WriteBody(text, pair.Value);
            }

            var nested = new List<Type>(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
            nested.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var item in nested) WriteType(text, item);
        }

        private static string Signature(MethodBase method)
        {
            var text = new StringBuilder();
            text.Append(method.IsConstructor ? "ctor " : "method ").Append(method.Name);
            if (method.IsGenericMethodDefinition) text.Append('`').Append(method.GetGenericArguments().Length);
            text.Append('(');
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++) { if (i != 0) text.Append(','); text.Append(Name(parameters[i].ParameterType)); }
            text.Append(')');
            var info = method as MethodInfo;
            if (info != null) text.Append(' ').Append(Name(info.ReturnType));
            text.Append(" a=").Append((int)method.Attributes);
            return text.ToString();
        }

        private static void WriteBody(StringBuilder text, MethodBase method)
        {
            MethodBody body;
            try { body = method.GetMethodBody(); }
            catch (Exception error) { text.Append(" body? ").Append(error.GetType().Name).Append('\n'); return; }
            if (body == null) { text.Append(" no body\n"); return; }
            text.Append(" stack=").Append(body.MaxStackSize).Append(" init=").Append(body.InitLocals ? 1 : 0).Append('\n');
            try
            {
                var locals = new List<LocalVariableInfo>(body.LocalVariables);
                locals.Sort((a, b) => a.LocalIndex.CompareTo(b.LocalIndex));
                foreach (var local in locals) text.Append(" local ").Append(Name(local.LocalType)).Append(local.IsPinned ? " pinned" : "").Append('\n');
            }
            catch (Exception error) { text.Append(" locals? ").Append(error.GetType().Name).Append('\n'); }
            foreach (var clause in body.ExceptionHandlingClauses)
            {
                text.Append(" clause ").Append((int)clause.Flags).Append(' ').Append(clause.TryOffset).Append(' ').Append(clause.TryLength)
                    .Append(' ').Append(clause.HandlerOffset).Append(' ').Append(clause.HandlerLength);
                if (clause.Flags == ExceptionHandlingClauseOptions.Clause) text.Append(' ').Append(Name(clause.CatchType));
                else if (clause.Flags == ExceptionHandlingClauseOptions.Filter) text.Append(" filter ").Append(clause.FilterOffset);
                text.Append('\n');
            }
            WriteIl(text, method, body.GetILAsByteArray());
        }

        private static void WriteIl(StringBuilder text, MethodBase method, byte[] il)
        {
            Type[] typeArguments = method.DeclaringType != null && method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
            Type[] methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
            var module = method.Module;
            int i = 0;
            while (i < il.Length)
            {
                OpCode op; int code = il[i++];
                if (code == 0xfe && i < il.Length)
                {
                    int second = il[i++];
                    if (!HasTwo[second]) { text.Append(" bad fe").Append(second).Append('\n'); return; }
                    op = Two[second];
                }
                else
                {
                    if (!HasOne[code]) { text.Append(" bad ").Append(code).Append('\n'); return; }
                    op = One[code];
                }
                text.Append(' ').Append(((ushort)op.Value).ToString("x", CultureInfo.InvariantCulture));
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        text.Append(' ').Append(il[i]); i += 1; break;
                    case OperandType.InlineVar:
                        text.Append(' ').Append(BitConverter.ToUInt16(il, i)); i += 2; break;
                    case OperandType.InlineI:
                    case OperandType.InlineBrTarget:
                    case OperandType.ShortInlineR:
                        text.Append(' ').Append(BitConverter.ToInt32(il, i)); i += 4; break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        text.Append(' ').Append(BitConverter.ToInt64(il, i)); i += 8; break;
                    case OperandType.InlineSwitch:
                    {
                        int count = BitConverter.ToInt32(il, i); i += 4;
                        text.Append(" [");
                        for (int n = 0; n < count; n++) { text.Append(BitConverter.ToInt32(il, i)).Append(','); i += 4; }
                        text.Append(']');
                        break;
                    }
                    case OperandType.InlineString:
                    {
                        int token = BitConverter.ToInt32(il, i); i += 4;
                        string value;
                        try { value = module.ResolveString(token); } catch (Exception error) { value = "?" + error.GetType().Name; }
                        text.Append(" \"").Append(value).Append('"');
                        break;
                    }
                    case OperandType.InlineSig:
                    {
                        int token = BitConverter.ToInt32(il, i); i += 4;
                        try { foreach (byte b in module.ResolveSignature(token)) text.Append(b.ToString("x2", CultureInfo.InvariantCulture)); }
                        catch (Exception error) { text.Append(" sig?").Append(error.GetType().Name); }
                        break;
                    }
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineType:
                    case OperandType.InlineTok:
                    {
                        int token = BitConverter.ToInt32(il, i); i += 4;
                        MemberInfo member;
                        try { member = module.ResolveMember(token, typeArguments, methodArguments); }
                        catch (Exception error) { text.Append(" ?").Append(error.GetType().Name); break; }
                        text.Append(' ').Append(Member(member));
                        break;
                    }
                    default:
                        text.Append(" operand?").Append((int)op.OperandType).Append('\n');
                        return;
                }
            }
            text.Append('\n');
        }

        private static string Member(MemberInfo member)
        {
            var type = member as Type;
            if (type != null) return "T:" + Name(type);
            var field = member as FieldInfo;
            if (field != null)
            {
                FieldInfo formal = field;
                try { formal = field.Module.ResolveField(field.MetadataToken); } catch (Exception) { }
                return "F:" + Name(field.DeclaringType) + "::" + field.Name + ":" + Name(formal.FieldType);
            }
            var method = member as MethodBase;
            if (method != null)
            {
                var text = new StringBuilder();
                text.Append("M:").Append(Name(method.DeclaringType)).Append("::").Append(method.Name);
                if (method.IsGenericMethod && !method.IsGenericMethodDefinition)
                {
                    text.Append('<');
                    var arguments = method.GetGenericArguments();
                    for (int i = 0; i < arguments.Length; i++) { if (i != 0) text.Append(','); text.Append(Name(arguments[i])); }
                    text.Append('>');
                }
                MethodBase formal = method;
                if (method.DeclaringType == null || !method.DeclaringType.IsArray)
                    try { formal = method.Module.ResolveMethod(method.MetadataToken); } catch (Exception) { }
                text.Append('(');
                var parameters = formal.GetParameters();
                for (int i = 0; i < parameters.Length; i++) { if (i != 0) text.Append(','); text.Append(Name(parameters[i].ParameterType)); }
                text.Append(')');
                var info = formal as MethodInfo;
                if (info != null) text.Append(Name(info.ReturnType));
                return text.ToString();
            }
            return "?:" + member.Name;
        }

        // Namespace and nesting path only: the defining assembly of a system
        // type differs between runtimes (mscorlib against System.Private.CoreLib).
        internal static string Name(Type type)
        {
            if (type == null) return "-";
            if (type.IsGenericParameter) return (type.DeclaringMethod != null ? "!!" : "!") + type.GenericParameterPosition;
            if (type.IsByRef) return Name(type.GetElementType()) + "&";
            if (type.IsPointer) return Name(type.GetElementType()) + "*";
            if (type.IsArray) { int rank = type.GetArrayRank(); return Name(type.GetElementType()) + "[" + (rank == 1 ? "" : rank.ToString(CultureInfo.InvariantCulture)) + "]"; }
            if (IsFunctionPointer(type)) return "System.IntPtr";
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                var text = new StringBuilder(Name(type.GetGenericTypeDefinition())).Append('<');
                var arguments = type.GetGenericArguments();
                for (int i = 0; i < arguments.Length; i++) { if (i != 0) text.Append(','); text.Append(Name(arguments[i])); }
                return text.Append('>').ToString();
            }
            if (type.IsNested) return Name(type.DeclaringType) + "/" + type.Name;
            return string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + "." + type.Name;
        }

        // Newer runtimes expose function pointer types; Mono reports them as IntPtr.
        private static readonly PropertyInfo FunctionPointerProperty = typeof(Type).GetProperty("IsFunctionPointer");
        private static bool IsFunctionPointer(Type type)
            => FunctionPointerProperty != null && (bool)FunctionPointerProperty.GetValue(type, null);

        private static string Constant(object value)
        {
            if (value == null) return "null";
            // Mono returns an enum constant boxed as the enum (prints its name);
            // other runtimes return the underlying integer.
            if (value is Enum) value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture);
            if (value is float) return "f" + BitConverter.ToInt32(BitConverter.GetBytes((float)value), 0).ToString(CultureInfo.InvariantCulture);
            if (value is double) return "d" + BitConverter.DoubleToInt64Bits((double)value).ToString(CultureInfo.InvariantCulture);
            if (value is string) return "\"" + value + "\"";
            if (value is char) return "c" + ((int)(char)value).ToString(CultureInfo.InvariantCulture);
            if (value is bool) return (bool)value ? "true" : "false";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }
}
