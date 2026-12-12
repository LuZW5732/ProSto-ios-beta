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

        public static Action<Traverse, Traverse> CopyFields = (source, target) =>
        {
            if (target.IsWriteable) target.SetValue(source.GetValue());
        };

        public static void IterateFields(object source, Action<Traverse> action)
        {
            var traverse = Create(source);
            foreach (var name in traverse.Fields()) action(traverse.Field(name));
        }

        public static void IterateFields(object source, object target, Action<Traverse, Traverse> action) =>
            IterateFields(source, target, (_, from, to) => action(from, to));

        public static void IterateFields(object source, object target, Action<string, Traverse, Traverse> action)
        {
            var from = Create(source);
            var to = Create(target);
            foreach (var name in from.Fields()) action(name, from.Field(name), to.Field(name));
        }

        public static void IterateProperties(object source, Action<Traverse> action)
        {
            var traverse = Create(source);
            foreach (var name in traverse.Properties()) action(traverse.Property(name));
        }

        public static void IterateProperties(object source, object target, Action<Traverse, Traverse> action) =>
            IterateProperties(source, target, (_, from, to) => action(from, to));

        public static void IterateProperties(object source, object target, Action<string, Traverse, Traverse> action)
        {
            var from = Create(source);
            var to = Create(target);
            foreach (var name in from.Properties()) action(name, from.Property(name), to.Property(name));
        }

        public override string ToString() => ((member as MethodInfo) ?? GetValue())?.ToString();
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
        public delegate bool ErrorHandler(CodeMatcher matcher, string error);

        internal static Func<ILGenerator, Label> DefineLabelBackend;
        internal static Func<ILGenerator, Type, LocalBuilder> DeclareLocalBackend;

        private readonly List<CodeInstruction> codes;
        private readonly ILGenerator generator;
        private Dictionary<string, CodeInstruction> lastMatches = new Dictionary<string, CodeInstruction>();
        private CodeMatch[] lastPattern;
        private int lastDirection;
        private bool lastEnd;
        private string lastError;
        private ErrorHandler errorHandler;

        public CodeMatcher() : this(Array.Empty<CodeInstruction>()) {}

        public CodeMatcher(IEnumerable<CodeInstruction> instructions, ILGenerator generator = null)
        {
            this.generator = generator;
            codes = instructions.Select(instruction => new CodeInstruction(instruction)).ToList();
        }

        public int Pos { get; private set; } = -1;
        public int Length => codes.Count;
        public int Remaining => Length - Math.Max(0, Pos);
        public bool IsValid => Pos >= 0 && Pos < Length;
        public bool IsInvalid => !IsValid;
        public CodeInstruction Instruction
        {
            get => codes[Pos];
            set => SetInstruction(value);
        }
        public ref OpCode Opcode => ref Instruction.opcode;
        public ref object Operand => ref Instruction.operand;
        public ref List<Label> Labels => ref Instruction.labels;
        public ref List<ExceptionBlock> Blocks => ref Instruction.blocks;

        public CodeMatcher Clone() => new CodeMatcher(codes, generator)
        {
            Pos = Pos,
            lastMatches = new Dictionary<string, CodeInstruction>(lastMatches),
            lastPattern = lastPattern,
            lastDirection = lastDirection,
            lastEnd = lastEnd,
            lastError = lastError,
            errorHandler = errorHandler
        };

        public CodeMatcher Reset(bool atFirstInstruction = true)
        {
            Pos = atFirstInstruction ? 0 : -1;
            lastMatches.Clear();
            lastPattern = null;
            lastError = null;
            return this;
        }

        public List<CodeInstruction> Instructions() => codes;
        public IEnumerable<CodeInstruction> InstructionEnumeration() => codes;
        public CodeInstruction InstructionAt(int offset) => codes[Pos + offset];

        public List<CodeInstruction> Instructions(int count)
        {
            if (Pos < 0 || count > Length - Pos)
                return Fail("Cannot retrieve instructions: range is out-of-bounds.", new List<CodeInstruction>());
            return CopyInstructions(Pos, count);
        }

        public List<CodeInstruction> InstructionsInRange(int start, int end)
        {
            if (start > end) (start, end) = (end, start);
            if (start < 0 || end >= Length)
                return Fail("Cannot retrieve instructions: range is out-of-bounds.", new List<CodeInstruction>());
            return CopyInstructions(start, end - start + 1);
        }

        public List<CodeInstruction> InstructionsWithOffsets(int startOffset, int endOffset) =>
            InstructionsInRange(Pos + startOffset, Pos + endOffset);

        private List<CodeInstruction> CopyInstructions(int start, int count) =>
            codes.GetRange(start, count).Select(instruction => new CodeInstruction(instruction)).ToList();

        public List<Label> DistinctLabels(IEnumerable<CodeInstruction> instructions) =>
            instructions.SelectMany(instruction => instruction.labels).Distinct().ToList();

        public bool ReportFailure(MethodBase method, Action<string> logger)
        {
            if (IsValid) return false;
            logger($"{lastError ?? "Unexpected code"} in {method}");
            return true;
        }

        public CodeMatcher OnError(ErrorHandler errorHandler)
        {
            this.errorHandler = errorHandler;
            return this;
        }

        private TResult Fail<TResult>(string error, TResult fallback)
        {
            if (errorHandler?.Invoke(this, error) == true) return fallback;
            lastError = error;
            throw new InvalidOperationException(error);
        }

        public CodeMatcher ThrowIfInvalid(string explanation)
        {
            if (explanation == null) throw new ArgumentNullException(nameof(explanation));
            return IsInvalid ? Fail(explanation + " - Current state is invalid", this) : this;
        }

        public CodeMatcher ThrowIfNotMatch(string explanation, params CodeMatch[] matches)
        {
            ThrowIfInvalid(explanation);
            return MatchesAt(Pos, matches) ? this : Fail(explanation + " - Match failed", this);
        }

        public CodeMatcher ThrowIfNotMatchForward(string explanation, params CodeMatch[] matches) =>
            ThrowIfNotMatchInDirection(explanation, 1, matches);

        public CodeMatcher ThrowIfNotMatchBack(string explanation, params CodeMatch[] matches) =>
            ThrowIfNotMatchInDirection(explanation, -1, matches);

        private CodeMatcher ThrowIfNotMatchInDirection(string explanation, int direction, CodeMatch[] matches)
        {
            ThrowIfInvalid(explanation);
            var originalPos = Pos;
            try
            {
                if (Match(direction, false, matches).IsInvalid)
                {
                    lastError = explanation + " - Match failed";
                    if (errorHandler == null) throw new InvalidOperationException(lastError);
                    errorHandler(this, lastError);
                }
                return this;
            }
            finally
            {
                Pos = originalPos;
            }
        }

        public CodeMatcher ThrowIfFalse(string explanation, Func<CodeMatcher, bool> stateCheckFunc)
        {
            if (stateCheckFunc == null) throw new ArgumentNullException(nameof(stateCheckFunc));
            ThrowIfInvalid(explanation);
            return stateCheckFunc(this) ? this : Fail(explanation + " - Check function returned false", this);
        }

        public CodeMatcher Do(Action<CodeMatcher> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            action(this);
            return this;
        }

        public CodeMatcher Start() { Pos = 0; return this; }
        public CodeMatcher End() { Pos = Length - 1; return this; }

        public CodeMatcher Advance(int offset = 1)
        {
            Pos += offset;
            if (IsInvalid) Pos = offset > 0 ? Length : -1;
            return this;
        }

        public CodeMatcher SearchForward(Func<CodeInstruction, bool> predicate) => Search(predicate, 1);
        public CodeMatcher SearchBackwards(Func<CodeInstruction, bool> predicate) => Search(predicate, -1);

        private CodeMatcher Search(Func<CodeInstruction, bool> predicate, int direction)
        {
            Pos = Math.Max(0, Pos);
            while (IsValid && !predicate(Instruction)) Pos += direction;
            lastError = IsInvalid ? $"Cannot find {predicate}" : null;
            return this;
        }

        public CodeMatcher MatchStartForward(params CodeMatch[] matches) => Match(1, false, matches);
        public CodeMatcher MatchEndForward(params CodeMatch[] matches) => Match(1, true, matches);
        public CodeMatcher MatchStartBackwards(params CodeMatch[] matches) => Match(-1, false, matches);
        public CodeMatcher MatchEndBackwards(params CodeMatch[] matches) => Match(-1, true, matches);
        public CodeMatcher MatchForward(bool useEnd, params CodeMatch[] matches) => Match(1, useEnd, matches);
        public CodeMatcher MatchBackwards(bool useEnd, params CodeMatch[] matches) => Match(-1, useEnd, matches);
        public CodeMatcher PrepareMatchStartForward(params CodeMatch[] matches) => Match(1, false, matches, true);
        public CodeMatcher PrepareMatchEndForward(params CodeMatch[] matches) => Match(1, true, matches, true);
        public CodeMatcher PrepareMatchStartBackwards(params CodeMatch[] matches) => Match(-1, false, matches, true);
        public CodeMatcher PrepareMatchEndBackwards(params CodeMatch[] matches) => Match(-1, true, matches, true);

        private CodeMatcher Match(int direction, bool useEnd, CodeMatch[] matches, bool prepareOnly = false)
        {
            lastDirection = direction;
            lastEnd = useEnd;
            lastPattern = matches;
            if (prepareOnly) return this;
            Pos = Math.Max(0, Pos);
            return RunMatch();
        }

        private CodeMatcher RunMatch()
        {
            while (IsValid)
            {
                if (MatchesAt(Pos, lastPattern))
                {
                    if (lastEnd) Pos += lastPattern.Length - 1;
                    break;
                }
                Pos += lastDirection;
            }
            lastError = IsInvalid ? $"Cannot find {lastPattern.Join()}" : null;
            return this;
        }

        private bool MatchesAt(int index, CodeMatch[] matches)
        {
            if (index < 0) return false;
            lastMatches.Clear();
            foreach (var match in matches)
            {
                if (index >= Length || !match.Matches(codes, codes[index])) return false;
                if (match.name != null) lastMatches.Add(match.name, codes[index]);
                index++;
            }
            return true;
        }

        public CodeMatcher Repeat(Action<CodeMatcher> matchAction, Action<string> notFoundAction = null)
        {
            if (lastPattern == null) return Fail("No previous Match operation - cannot repeat", this);
            var count = 0;
            while (IsValid)
            {
                matchAction(this);
                RunMatch();
                count++;
            }
            lastPattern = null;
            if (count == 0) notFoundAction?.Invoke(lastError);
            return this;
        }

        public CodeInstruction NamedMatch(string name) => lastMatches[name];

        public CodeMatcher Set(OpCode opcode, object operand)
        {
            if (IsInvalid) return Fail("Cannot set values at invalid position.", this);
            Opcode = opcode;
            Operand = operand;
            return this;
        }

        public CodeMatcher SetAndAdvance(OpCode opcode, object operand)
        {
            Set(opcode, operand);
            Pos++;
            return this;
        }

        public CodeMatcher SetOpcodeAndAdvance(OpCode opcode)
        {
            if (IsInvalid) return Fail("Cannot set opcode at invalid position.", this);
            Opcode = opcode;
            Pos++;
            return this;
        }

        public CodeMatcher SetOperandAndAdvance(object operand)
        {
            if (IsInvalid) return Fail("Cannot set operand at invalid position.", this);
            Operand = operand;
            Pos++;
            return this;
        }

        public CodeMatcher SetInstruction(CodeInstruction instruction)
        {
            if (IsInvalid) return Fail("Cannot set instruction/opcode at invalid position.", this);
            codes[Pos] = instruction;
            return this;
        }

        public CodeMatcher SetInstructionAndAdvance(CodeInstruction instruction)
        {
            SetInstruction(instruction);
            Pos++;
            return this;
        }

        public CodeMatcher DeclareLocal(Type variableType, out LocalBuilder localVariable)
        {
            var declare = DeclareLocalBackend;
            localVariable = default;
            if (generator == null) return Fail("Generator must be provided to use this method", this);
            if (declare == null) return Fail("The inspection local allocator is unavailable.", this);
            localVariable = declare(generator, variableType);
            return this;
        }

        public CodeMatcher DefineLabel(out Label label)
        {
            TryDefineLabel(out label);
            return this;
        }

        private bool TryDefineLabel(out Label label)
        {
            var define = DefineLabelBackend;
            label = default;
            if (generator == null) return Fail("Generator must be provided to use this method", false);
            if (define == null) return Fail("The inspection label allocator is unavailable.", false);
            label = define(generator);
            return true;
        }

        public CodeMatcher CreateLabel(out Label label) => CreateLabelAt(Pos, out label);
        public CodeMatcher CreateLabelWithOffsets(int offset, out Label label) => CreateLabelAt(Pos + offset, out label);

        public CodeMatcher CreateLabelAt(int position, out Label label)
        {
            TryCreateLabelAt(position, out label);
            return this;
        }

        private bool TryCreateLabelAt(int position, out Label label)
        {
            label = default;
            if (position < 0 || position >= Length) return Fail("Cannot add labels at invalid position.", false);
            if (!TryDefineLabel(out label)) return false;
            codes[position].labels.Add(label);
            return true;
        }

        public CodeMatcher AddLabels(IEnumerable<Label> labels) => AddLabelsAt(Pos, labels);

        public CodeMatcher AddLabelsAt(int position, IEnumerable<Label> labels)
        {
            if (position < 0 || position >= Length) return Fail("Cannot add labels at invalid position.", this);
            codes[position].labels.AddRange(labels);
            return this;
        }

        public CodeMatcher SetJumpTo(OpCode opcode, int destination, out Label label)
        {
            label = default;
            if (IsInvalid) return Fail("Cannot set values at invalid position.", this);
            return TryCreateLabelAt(destination, out label) ? Set(opcode, label) : this;
        }

        public CodeMatcher Insert(params CodeInstruction[] instructions) => Insert((IEnumerable<CodeInstruction>)instructions);
        public CodeMatcher Insert(IEnumerable<CodeInstruction> instructions) => InsertBefore(instructions, false);
        public CodeMatcher InsertAndAdvance(params CodeInstruction[] instructions) => InsertAndAdvance((IEnumerable<CodeInstruction>)instructions);
        public CodeMatcher InsertAndAdvance(IEnumerable<CodeInstruction> instructions) => InsertBefore(instructions, true);

        private CodeMatcher InsertBefore(IEnumerable<CodeInstruction> instructions, bool advance)
        {
            var batch = instructions?.ToArray();
            if (batch == null || batch.Any(instruction => instruction == null))
                throw new ArgumentNullException(nameof(instructions));
            if (advance && batch.Length == 0) return this;
            if (IsInvalid) return Fail("Cannot insert instructions at invalid position.", this);
            codes.InsertRange(Pos, batch);
            if (advance) Pos += batch.Length;
            return this;
        }

        public CodeMatcher InsertAfter(params CodeInstruction[] instructions) => InsertAfter(instructions, false, true);
        public CodeMatcher InsertAfter(IEnumerable<CodeInstruction> instructions) => InsertAfter(instructions, false, false);
        public CodeMatcher InsertAfterAndAdvance(params CodeInstruction[] instructions) => InsertAfter(instructions, true, true);
        public CodeMatcher InsertAfterAndAdvance(IEnumerable<CodeInstruction> instructions) => InsertAfter(instructions, true, false);

        private CodeMatcher InsertAfter(IEnumerable<CodeInstruction> instructions, bool advance, bool throwOnNull)
        {
            var batch = instructions?.ToArray();
            if (batch == null || batch.Any(instruction => instruction == null))
            {
                if (throwOnNull) throw new ArgumentNullException(nameof(instructions));
                return Fail("Cannot insert null instructions.", this);
            }
            if (IsInvalid) return Fail("Cannot insert instructions at invalid position.", this);
            codes.InsertRange(Pos + 1, batch);
            if (advance) Pos += batch.Length;
            return this;
        }

        public CodeMatcher InsertBranch(OpCode opcode, int destination) => InsertBranch(opcode, destination, false, false);
        public CodeMatcher InsertBranchAndAdvance(OpCode opcode, int destination) => InsertBranch(opcode, destination, false, true);
        public CodeMatcher InsertBranchAfter(OpCode opcode, int destination) => InsertBranch(opcode, destination, true, false);
        public CodeMatcher InsertBranchAfterAndAdvance(OpCode opcode, int destination) => InsertBranch(opcode, destination, true, true);

        private CodeMatcher InsertBranch(OpCode opcode, int destination, bool after, bool advance)
        {
            if (IsInvalid) return Fail("Cannot insert instructions at invalid position.", this);
            if (!TryCreateLabelAt(destination, out var label)) return this;
            codes.Insert(Pos + (after ? 1 : 0), new CodeInstruction(opcode, label));
            if (advance) Pos++;
            return this;
        }

        public CodeMatcher RemoveInstruction()
        {
            if (IsInvalid) return Fail("Cannot remove instructions from an invalid position.", this);
            codes.RemoveAt(Pos);
            return this;
        }

        public CodeMatcher RemoveInstructions(int count)
        {
            if (IsInvalid || count > Length - Pos)
                return Fail("Cannot remove instructions from an invalid or out-of-range position.", this);
            codes.RemoveRange(Pos, count);
            return this;
        }

        public CodeMatcher RemoveInstructionsInRange(int start, int end)
        {
            if (start > end) (start, end) = (end, start);
            if (start < 0 || end >= Length) return Fail("Cannot remove instructions: range is out-of-bounds.", this);
            codes.RemoveRange(start, end - start + 1);
            return this;
        }

        public CodeMatcher RemoveInstructionsWithOffsets(int startOffset, int endOffset) =>
            RemoveInstructionsInRange(Pos + startOffset, Pos + endOffset);

        public CodeMatcher RemoveSearchForward(Func<CodeInstruction, bool> predicate) =>
            RemoveUntil(finder => finder.SearchForward(predicate), true);

        public CodeMatcher RemoveSearchBackward(Func<CodeInstruction, bool> predicate) =>
            RemoveUntil(finder => finder.SearchBackwards(predicate), false);

        public CodeMatcher RemoveUntilForward(params CodeMatch[] matches) =>
            RemoveUntil(finder => finder.MatchStartForward(matches), true);

        public CodeMatcher RemoveUntilBackward(params CodeMatch[] matches) =>
            RemoveUntil(finder => finder.MatchEndBackwards(matches), false);

        private CodeMatcher RemoveUntil(Func<CodeMatcher, CodeMatcher> find, bool forward)
        {
            if (IsInvalid) return Fail("Cannot remove instructions from an invalid position.", this);
            var finder = find(Clone());
            if (finder.IsInvalid)
            {
                lastError = finder.lastError;
                Pos = forward ? Length : -1;
                return this;
            }
            if (forward)
            {
                if (finder.Pos > Pos) RemoveInstructionsInRange(Pos, finder.Pos - 1);
            }
            else
            {
                if (Pos > finder.Pos) RemoveInstructionsInRange(finder.Pos + 1, Pos);
                Pos = finder.Pos;
            }
            return this;
        }
    }
}
