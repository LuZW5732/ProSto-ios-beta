using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace HarmonyLib
{
    public static class SymbolExtensions
    {
        public static MethodInfo GetMethodInfo(Expression<Action> expression) => GetMethodInfo((LambdaExpression)expression);

        public static MethodInfo GetMethodInfo<T>(Expression<Action<T>> expression) => GetMethodInfo((LambdaExpression)expression);

        public static MethodInfo GetMethodInfo<T, TResult>(Expression<Func<T, TResult>> expression) => GetMethodInfo((LambdaExpression)expression);

        public static MethodInfo GetMethodInfo(LambdaExpression expression)
        {
            if (expression == null) throw new ArgumentNullException(nameof(expression));
            var body = expression.Body;
            while (body is UnaryExpression conversion &&
                (conversion.NodeType == ExpressionType.Convert || conversion.NodeType == ExpressionType.ConvertChecked))
            {
                body = conversion.Operand;
            }
            if (body is MethodCallExpression call) return call.Method;
            throw new ArgumentException("The expression must call a method.", nameof(expression));
        }
    }

    public static class GeneralExtensions
    {
        public static string Join<T>(this IEnumerable<T> values, Func<T, string> converter = null, string delimiter = ", ")
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            converter ??= value => value.ToString();
            var result = new StringBuilder();
            foreach (var value in values)
            {
                if (result.Length > 0) result.Append(delimiter);
                result.Append(converter(value));
            }
            return result.ToString();
        }

        public static string FullDescription(this Type type)
        {
            if (type == null) return "null";
            var name = string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + "." + type.Name;
            return type.IsGenericType
                ? $"{name}<{type.GetGenericArguments().Join(argument => argument.FullDescription())}>"
                : name;
        }

        public static string FullDescription(this MethodBase member)
        {
            if (member == null) return "null";
            var result = new StringBuilder();
            if (member.IsStatic) result.Append("static ");
            if (member.IsAbstract) result.Append("abstract ");
            if (member.IsVirtual) result.Append("virtual ");
            result.Append((member is ConstructorInfo ? typeof(void) : (member as MethodInfo)?.ReturnType).FullDescription());
            result.Append(' ');
            if (member.DeclaringType != null) result.Append(member.DeclaringType.FullDescription()).Append("::");
            result.Append(member.Name).Append('(');
            result.Append(member.GetParameters().Join(parameter => $"{parameter.ParameterType.FullDescription()} {parameter.Name}"));
            return result.Append(')').ToString();
        }

        public static Type[] Types(this ParameterInfo[] pinfo) => pinfo.Select(parameter => parameter.ParameterType).ToArray();

        public static T GetValueSafe<S, T>(this Dictionary<S, T> dictionary, S key) =>
            dictionary.TryGetValue(key, out var value) ? value : default;

        public static T GetTypedValue<T>(this Dictionary<string, object> dictionary, string key) =>
            dictionary.TryGetValue(key, out var value) && value is T typed ? typed : default;

        public static string ToLiteral(this string input, string quoteChar = "\"")
        {
            var result = new StringBuilder(input.Length + 2).Append(quoteChar);
            foreach (char character in input)
            {
                result.Append(character switch
                {
                    '\'' => @"\'",
                    '"' => "\\\"",
                    '\\' => @"\\",
                    '\0' => @"\0",
                    '\a' => @"\a",
                    '\b' => @"\b",
                    '\f' => @"\f",
                    '\n' => @"\n",
                    '\r' => @"\r",
                    '\t' => @"\t",
                    '\v' => @"\v",
                    _ => character >= ' ' && character <= '~' ? character.ToString() : @"\u" + ((int)character).ToString("x4"),
                });
            }
            return result.Append(quoteChar).ToString();
        }
    }

    public static class CollectionExtensions
    {
        public static void Do<T>(this IEnumerable<T> sequence, Action<T> action)
        {
            if (sequence == null) return;
            foreach (var item in sequence) action(item);
        }

        public static void DoIf<T>(this IEnumerable<T> sequence, Func<T, bool> condition, Action<T> action) =>
            sequence.Where(condition).Do(action);

        public static IEnumerable<T> AddItem<T>(this IEnumerable<T> sequence, T item) =>
            (sequence ?? Enumerable.Empty<T>()).Append(item);

        public static T[] AddRangeToArray<T>(this T[] sequence, T[] items)
        {
            var result = new T[(sequence?.Length ?? 0) + items.Length];
            sequence?.CopyTo(result, 0);
            items.CopyTo(result, sequence?.Length ?? 0);
            return result;
        }

        public static T[] AddToArray<T>(this T[] sequence, T item) => sequence.AddItem(item).ToArray();
    }

    public static class FileLog
    {
        public static bool ResetBuffer;
        public static string logPath;

        // Keep the mod-facing logging ABI without allowing mods to write arbitrary paths.
        public static void Log(string str) {}
        public static void LogBuffered(string str) {}
        public static void LogBuffered(List<string> strings) {}
        public static void FlushBuffer() {}
        public static void Reset() {}
        public static void Debug(string str) {}
    }

    public class Traverse
    {
        private readonly object root;
        private readonly Type type;
        private readonly MemberInfo member;
        private readonly object[] arguments;

        public Traverse(Type type) { this.type = type; }
        public Traverse(object root) { this.root = root; type = root?.GetType(); }
        private Traverse(Traverse target, MemberInfo member, object[] arguments)
        {
            root = target.root;
            type = member is MethodInfo method ? method.ReturnType :
                root?.GetType() ?? (member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType);
            this.member = member;
            this.arguments = arguments;
        }

        public static Traverse Create(object root) => new Traverse(root);
        public static Traverse Create(Type type) => new Traverse(type);
        public static Traverse Create<T>() => Create(typeof(T));
        public static Traverse CreateWithType(string name) => Create(AccessTools.TypeByName(name));

        private Traverse Resolve()
        {
            if (member == null) return this;
            if (root == null && member is MethodInfo method && !method.IsStatic) return this;
            if (root == null && member is PropertyInfo property && property.GetGetMethod(true)?.IsStatic != true) return this;
            return Create(GetValue());
        }
        private Traverse Select(MemberInfo selected, object[] args = null) =>
            selected == null ? Create((Type)null) : new Traverse(this, selected, args);

        public Traverse Field(string name)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            var target = Resolve();
            var field = AccessTools.Field(target.type, name);
            return target.Select(field != null && (field.IsStatic || target.root != null) ? field : null);
        }
        public Traverse<T> Field<T>(string name) => new Traverse<T>(Field(name));

        public Traverse Property(string name, object[] index = null)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            var target = Resolve();
            return target.Select(AccessTools.Property(target.type, name), index);
        }
        public Traverse<T> Property<T>(string name, object[] index = null) => new Traverse<T>(Property(name, index));

        public Traverse Method(string name, params object[] arguments) =>
            Method(name, (arguments ?? Array.Empty<object>()).Select(arg => arg?.GetType() ?? typeof(object)).ToArray(), arguments);
        public Traverse Method(string name, Type[] paramTypes, object[] arguments = null)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            var target = Resolve();
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic |
                BindingFlags.Public | BindingFlags.DeclaredOnly;
            for (var declaring = target.type; declaring != null; declaring = declaring.BaseType)
            {
                var method = declaring.GetMethod(name, flags, null, paramTypes ?? System.Type.EmptyTypes, null);
                if (method != null) return target.Select(method, arguments);
            }
            return Create((Type)null);
        }
        public Traverse Type(string name)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                var nested = declaring.GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic);
                if (nested != null) return Create(nested);
            }
            return Create((Type)null);
        }

        public bool IsField => member is FieldInfo;
        public bool IsProperty => member is PropertyInfo;
        public bool IsWriteable => member is FieldInfo f ? !(f.IsStatic && (f.IsLiteral || f.IsInitOnly)) :
            member is PropertyInfo p && p.CanWrite;
        public bool FieldExists() => IsField;
        public bool PropertyExists() => IsProperty;
        public bool MethodExists() => member is MethodInfo;
        public bool TypeExists() => type != null;
        public List<string> Fields() => AccessTools.GetDeclaredFields(Resolve().type).Select(f => f.Name).ToList();
        public List<string> Properties() => AccessTools.GetDeclaredProperties(Resolve().type).Select(p => p.Name).ToList();
        public List<string> Methods() => AccessTools.GetDeclaredMethods(Resolve().type).Select(m => m.Name).ToList();

        public object GetValue()
        {
            if (member is FieldInfo field) return field.GetValue(root);
            if (member is PropertyInfo property) return property.GetValue(root, arguments);
            if (member is MethodInfo method) return method.Invoke(root, arguments);
            return root ?? type;
        }
        public object GetValue(params object[] arguments) => member is MethodInfo method ?
            method.Invoke(root, arguments) : throw new InvalidOperationException("Traverse requires a method for invocation.");
        public T GetValue<T>() => (T)(GetValue() ?? default(T));
        public T GetValue<T>(params object[] arguments) => (T)GetValue(arguments);
        public Type GetValueType()
        {
            if (member is FieldInfo field) return field.FieldType;
            if (member is PropertyInfo property) return property.PropertyType;
            return null;
        }
        public Traverse SetValue(object value)
        {
            if (member is FieldInfo field) field.SetValue(root, value);
            if (member is PropertyInfo property) property.SetValue(root, value, arguments);
            if (member is MethodInfo) throw new InvalidOperationException("Cannot assign to a method.");
            return this;
        }
    }

    public class Traverse<T>
    {
        private readonly Traverse traverse;
        public Traverse(Traverse traverse) { this.traverse = traverse; }
        public T Value { get => traverse.GetValue<T>(); set => traverse.SetValue(value); }
    }

    public class CodeMatch : CodeInstruction
    {
        public string name;
        public HashSet<OpCode> opcodeSet = new HashSet<OpCode>();
        public List<object> operands = new List<object>();
        public List<int> jumpsFrom = new List<int>();
        public List<int> jumpsTo = new List<int>();
        public Func<CodeInstruction, bool> predicate;

        public CodeMatch(OpCode? opcode = null, object operand = null, string name = null)
            : base(opcode.GetValueOrDefault(), operand)
        {
            this.name = name;
            if (opcode.HasValue) opcodeSet.Add(opcode.Value);
            if (operand != null) operands.Add(operand);
        }
        public CodeMatch(CodeInstruction instruction, string name = null) : this(instruction.opcode, instruction.operand, name) {}
        public CodeMatch(Func<CodeInstruction, bool> predicate, string name = null) : this(name: name)
        { this.predicate = predicate; }

        public bool Matches(List<CodeInstruction> codes, CodeInstruction instruction)
        {
            if (predicate != null) return predicate(instruction);
            if (opcodeSet.Count > 0 && !opcodeSet.Contains(instruction.opcode)) return false;
            if (operands.Count > 0 && !operands.Contains(instruction.operand)) return false;
            if (labels.Count > 0 && !labels.Intersect(instruction.labels).Any()) return false;
            if (blocks.Count > 0 && !blocks.Intersect(instruction.blocks).Any()) return false;
            if (jumpsFrom.Count > 0 && !jumpsFrom.Any(i => codes[i].operand is Label l && instruction.labels.Contains(l))) return false;
            if (jumpsTo.Count > 0 && !(instruction.operand is Label destination &&
                jumpsTo.Any(i => i >= 0 && i < codes.Count && codes[i].labels.Contains(destination)))) return false;
            return true;
        }
    }

    public class CodeMatcher
    {
        private readonly List<CodeInstruction> codes;
        private CodeMatch[] lastPattern;
        private int lastDirection;
        private bool lastEnd;
        public CodeMatcher() : this(Array.Empty<CodeInstruction>()) {}
        public CodeMatcher(IEnumerable<CodeInstruction> instructions, ILGenerator generator = null)
        { codes = instructions.Select(instruction => new CodeInstruction(instruction)).ToList(); }
        public int Pos { get; private set; } = -1;
        public int Length => codes.Count;
        public int Remaining => Length - Math.Max(0, Pos);
        public bool IsValid => Pos >= 0 && Pos < Length;
        public bool IsInvalid => !IsValid;
        public CodeInstruction Instruction => codes[Pos];
        public ref OpCode Opcode => ref Instruction.opcode;
        public ref object Operand => ref Instruction.operand;
        public ref List<Label> Labels => ref Instruction.labels;
        public ref List<ExceptionBlock> Blocks => ref Instruction.blocks;
        public List<CodeInstruction> Instructions() => codes;
        public List<CodeInstruction> Instructions(int count)
        {
            if (Pos < 0 || Pos + count > Length) throw new InvalidOperationException("Instruction range exceeds bounds.");
            return codes.GetRange(Pos, count).Select(instruction => new CodeInstruction(instruction)).ToList();
        }
        public IEnumerable<CodeInstruction> InstructionEnumeration() => codes;
        public CodeInstruction InstructionAt(int offset) => codes[Pos + offset];
        public CodeMatcher Start() { Pos = 0; return this; }
        public CodeMatcher End() { Pos = Length - 1; return this; }
        public CodeMatcher Advance(int offset = 1)
        {
            Pos += offset;
            if (IsInvalid) Pos = offset > 0 ? Length : -1;
            return this;
        }

        private bool MatchesAt(int index, CodeMatch[] matches)
        {
            if (index < 0 || index + matches.Length > Length) return false;
            for (int i = 0; i < matches.Length; i++)
                if (!matches[i].Matches(codes, codes[index + i])) return false;
            return true;
        }
        private CodeMatcher Match(int direction, bool useEnd, CodeMatch[] matches)
        {
            lastDirection = direction;
            lastEnd = useEnd;
            lastPattern = matches;
            if (Pos < 0) Pos = 0;
            while (IsValid)
            {
                if (MatchesAt(Pos, matches))
                {
                    if (useEnd) Pos += matches.Length - 1;
                    break;
                }
                Pos += direction;
            }
            return this;
        }
        public CodeMatcher MatchStartForward(params CodeMatch[] matches) => Match(1, false, matches);
        public CodeMatcher MatchEndForward(params CodeMatch[] matches) => Match(1, true, matches);
        public CodeMatcher MatchStartBackwards(params CodeMatch[] matches) => Match(-1, false, matches);
        public CodeMatcher MatchEndBackwards(params CodeMatch[] matches) => Match(-1, true, matches);
        public CodeMatcher MatchForward(bool useEnd, params CodeMatch[] matches) => Match(1, useEnd, matches);
        public CodeMatcher MatchBackwards(bool useEnd, params CodeMatch[] matches) => Match(-1, useEnd, matches);
        public CodeMatcher ThrowIfInvalid(string explanation)
        {
            if (IsInvalid) throw new InvalidOperationException(explanation);
            return this;
        }
        public CodeMatcher ThrowIfNotMatch(string explanation, params CodeMatch[] matches)
        {
            if (!IsValid || !MatchesAt(Pos, matches)) throw new InvalidOperationException(explanation);
            return this;
        }
        public CodeMatcher Repeat(Action<CodeMatcher> matchAction, Action<string> notFoundAction = null)
        {
            var pattern = lastPattern ?? throw new InvalidOperationException("Repeat requires a previous match.");
            int direction = lastDirection;
            bool end = lastEnd;
            if (IsInvalid) notFoundAction?.Invoke("No matching instruction sequence.");
            while (IsValid)
            {
                matchAction(this);
                if (IsValid) Match(direction, end, pattern);
            }
            lastPattern = null;
            return this;
        }

        public CodeMatcher Insert(params CodeInstruction[] instructions) => Insert((IEnumerable<CodeInstruction>)instructions);
        public CodeMatcher Insert(IEnumerable<CodeInstruction> instructions)
        {
            if (instructions == null) throw new ArgumentNullException(nameof(instructions));
            var batch = instructions.ToArray();
            if (batch.Any(i => i == null)) throw new ArgumentNullException(nameof(instructions));
            ThrowIfInvalid("Cannot insert instructions at invalid position.");
            codes.InsertRange(Pos, batch);
            return this;
        }
        public CodeMatcher InsertAndAdvance(params CodeInstruction[] instructions) => InsertAndAdvance((IEnumerable<CodeInstruction>)instructions);
        public CodeMatcher InsertAndAdvance(IEnumerable<CodeInstruction> instructions)
        {
            int length = Length;
            Insert(instructions);
            return Advance(Length - length);
        }
        public CodeMatcher Set(OpCode opcode, object operand)
        {
            ThrowIfInvalid("Cannot edit an invalid position.");
            Opcode = opcode;
            Operand = operand;
            return this;
        }
        public CodeMatcher SetOpcodeAndAdvance(OpCode opcode)
        {
            ThrowIfInvalid("Cannot edit an invalid position.");
            Opcode = opcode;
            return Advance(1);
        }
        public CodeMatcher SetOperandAndAdvance(object operand)
        {
            ThrowIfInvalid("Cannot edit an invalid position.");
            Operand = operand;
            return Advance(1);
        }
        public CodeMatcher SetInstruction(CodeInstruction instruction)
        {
            ThrowIfInvalid("Cannot edit an invalid position.");
            codes[Pos] = instruction;
            return this;
        }
        public CodeMatcher SetInstructionAndAdvance(CodeInstruction instruction) { SetInstruction(instruction); return Advance(1); }
        public CodeMatcher RemoveInstruction() => RemoveInstructions(1);
        public CodeMatcher RemoveInstructions(int count)
        {
            if (IsInvalid || Pos + count > Length) throw new InvalidOperationException("Removal range exceeds bounds.");
            codes.RemoveRange(Pos, count);
            return this;
        }
    }
}
