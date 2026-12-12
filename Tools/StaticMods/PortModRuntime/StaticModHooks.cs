using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Threading;

#if PROSTO_INTERP
[assembly: InternalsVisibleTo("Assembly-CSharp")]
#endif

namespace ProbablyStolen.Port.Mods
{
    // Only explicitly woven methods can accept callbacks.
    // Wrapped methods can also select an interpreted replacement body.
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor)]
    public sealed class StaticHookTargetAttribute : Attribute
    {
        public readonly int SlotId;
        public StaticHookTargetAttribute() : this(-1) { }
        public StaticHookTargetAttribute(int slotId = -1) { SlotId = slotId; }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class PortFieldRefAccessorAttribute : Attribute
    {
        public readonly string FieldName;
        public PortFieldRefAccessorAttribute(string fieldName) { FieldName = fieldName; }
    }

    public sealed class HookCallback
    {
        public readonly MethodInfo Method;
        public readonly int Priority;
        internal readonly string OwnerId;
        internal readonly string[] Before;
        internal readonly string[] After;
        internal readonly bool Debug;
        private readonly string[] argumentNames;
        public HookCallback(MethodInfo method, int priority = 400,
            string ownerId = null, string[] before = null, string[] after = null)
            : this(method, priority, ownerId, before, after, false) { }

        internal HookCallback(MethodInfo method, int priority, string ownerId, string[] before,
            string[] after, bool debug, string[] argumentNames = null)
        {
            Method = method ?? throw new ArgumentNullException(nameof(method));
            Priority = priority;
            OwnerId = ownerId;
            Before = before?.ToArray() ?? Array.Empty<string>();
            After = after?.ToArray() ?? Array.Empty<string>();
            Debug = debug;
            this.argumentNames = argumentNames?.ToArray() ?? Array.Empty<string>();
            if (!method.IsStatic || method.ContainsGenericParameters)
                throw new NotSupportedException("Callbacks must be closed static methods.");
        }

        internal string ArgumentName(ParameterInfo parameter)
            => parameter.Position < argumentNames.Length
                ? argumentNames[parameter.Position] ?? parameter.Name
                : parameter.Name;
    }

    public static class StaticModHooks
    {
        internal enum Stage { Prefix, Postfix, Finalizer, All, Transpiler, ReversePatch }

        internal sealed class PatchSnapshot
        {
            internal Stage Stage { get; }
            internal string Owner { get; }
            internal string OwnerId { get; }
            internal MethodInfo Method { get; }
            internal int Priority { get; }
            internal long Sequence { get; }
            internal IReadOnlyList<string> Before { get; }
            internal IReadOnlyList<string> After { get; }
            internal bool Debug { get; }

            internal PatchSnapshot(Stage stage, string owner, HookCallback callback, long sequence)
            {
                Stage = stage;
                Owner = owner;
                OwnerId = callback.OwnerId ?? owner;
                Method = callback.Method;
                Priority = callback.Priority;
                Sequence = sequence;
                Before = Array.AsReadOnly(callback.Before.ToArray());
                After = Array.AsReadOnly(callback.After.ToArray());
                Debug = callback.Debug;
            }
        }
        private sealed class Entry
        {
            public long Sequence;
            public string Owner;
            public Stage Stage;
            public HookCallback Callback;
            public FieldInfo[] Fields;
        }
        private sealed class TargetHooks
        {
            public readonly List<Entry> Entries = new List<Entry>();
            public Func<object, object[], object> Body;
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<MethodBase, TargetHooks> Targets = new Dictionary<MethodBase, TargetHooks>();
        private static bool[] slotHasHooks = Array.Empty<bool>();
        private static MethodBase[] slotTargets = Array.Empty<MethodBase>();
        private static int nextDynamicSlot = 50000;
        private static long sequence;
        [ThreadStatic] private static int _bypassSlot;

        public delegate object WovenOriginalInvoker(object instance, object[] args);

        public static int AllocateDynamicSlot() => Interlocked.Increment(ref nextDynamicSlot);

        public static int BeginBypassSlot(int slot)
        {
            int previous = _bypassSlot;
            _bypassSlot = slot >= 0 ? slot + 1 : 0;
            return previous;
        }

        public static void EndBypassSlot(int previous) => _bypassSlot = previous;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsSlotActive(int slotId)
        {
            if (_bypassSlot != 0 && _bypassSlot - 1 == slotId) return false;
            var slots = Volatile.Read(ref slotHasHooks);
            return (uint)slotId < (uint)slots.Length && Volatile.Read(ref slots[slotId]);
        }

        // Slot state and method-cache resizing are serialized with hook registration.
        private static void UpdateSlot(int slotId, MethodBase target)
        {
            if (slotId < 0) return;
            var slots = slotHasHooks;
            if (slotId >= slots.Length)
            {
                int size = Math.Max(slotId + 1, Math.Max(16, slots.Length * 2));
                Array.Resize(ref slotTargets, size);
                Array.Resize(ref slots, size);
            }
            slotTargets[slotId] = target;
            Volatile.Write(ref slots[slotId], target != null);
            if (slots != slotHasHooks) Volatile.Write(ref slotHasHooks, slots);
        }

        private static void UpdateAfterRemoval(MethodBase target, TargetHooks hooks)
        {
            if (hooks.Entries.Count != 0 || hooks.Body != null) return;
            Targets.Remove(target);
            UpdateSlot(target.GetCustomAttribute<StaticHookTargetAttribute>(false).SlotId, null);
        }

        private static void RemoveEntries(MethodBase target, TargetHooks hooks, Predicate<Entry> matches)
        {
            hooks.Entries.RemoveAll(entry =>
            {
                if (!matches(entry)) return false;
                if (entry.Stage == Stage.Transpiler || entry.Stage == Stage.ReversePatch) hooks.Body = null;
                return true;
            });
            UpdateAfterRemoval(target, hooks);
        }

        internal static void ApplyChanges(Action changes)
        {
            lock (Gate) changes();
        }

        internal static Func<object, object[], object> GetTranspiledBody(MethodBase target)
        {
            lock (Gate) return Targets.TryGetValue(target, out var hooks) ? hooks.Body : null;
        }

        public static void SetTranspiledBody(MethodBase target, Func<object, object[], object> body)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (body != null) EnsureTranspilerTarget(target);
            var marker = target.GetCustomAttribute<StaticHookTargetAttribute>(false);
            if (marker == null)
                throw new NotSupportedException("No build-time callback entry: " + target.DeclaringType + "." + target.Name);
            lock (Gate)
            {
                if (!Targets.TryGetValue(target, out var hooks))
                {
                    if (body == null) return;
                    Targets[target] = hooks = new TargetHooks();
                }
                hooks.Body = body;
                if (body == null) UpdateAfterRemoval(target, hooks);
                else UpdateSlot(marker.SlotId, target);
            }
        }

        internal static void EnsureTranspilerTarget(MethodBase target)
        {
            if (target is ConstructorInfo)
                throw new NotSupportedException(target.IsStatic ? "Transpilers on static constructors are not supported."
                    : "Transpilers on instance constructors are not supported.");
        }

        public static object InvokeWoven(int slotId, RuntimeMethodHandle methodHandle,
            RuntimeTypeHandle declaringTypeHandle, object instance, object[] args, WovenOriginalInvoker original)
        {
            if (_bypassSlot != 0 && _bypassSlot - 1 == slotId) return original(instance, args);
            MethodBase target;
            lock (Gate)
            {
                if ((uint)slotId < (uint)slotTargets.Length)
                    target = slotTargets[slotId] ?? (slotTargets[slotId] =
                        MethodBase.GetMethodFromHandle(methodHandle, declaringTypeHandle));
                else
                    target = MethodBase.GetMethodFromHandle(methodHandle, declaringTypeHandle);
            }
            return InvokeCore<object>(target, instance, args, null, original);
        }

        public static object Invoke(int slotId, object instance, object[] args, WovenOriginalInvoker original)
        {
            if (_bypassSlot != 0 && _bypassSlot - 1 == slotId) return original(instance, args);
            MethodBase target;
            lock (Gate)
                target = (uint)slotId < (uint)slotTargets.Length ? slotTargets[slotId] : null;
            // A concurrent unpatch can clear the slot after the wrapper checks it.
            return target == null ? original(instance, args) : InvokeCore<object>(target, instance, args, null, original);
        }

        public static WovenOriginalInvoker PublishWovenInvoker(ref WovenOriginalInvoker cache, WovenOriginalInvoker candidate)
            => Interlocked.CompareExchange(ref cache, candidate, null) ?? candidate;

        public static MethodInfo ResolveFieldRefAccessor(Type declaringType, string fieldName, Type fieldType)
        {
            if (declaringType == null) throw new ArgumentNullException(nameof(declaringType));
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (fieldType == null) throw new ArgumentNullException(nameof(fieldType));
            var field = FindField(declaringType, fieldName);
            if (field == null) throw new MissingFieldException(declaringType.FullName, fieldName);
            if (field.DeclaringType.Assembly != declaringType.Assembly || field.IsStatic || field.IsInitOnly ||
                field.IsLiteral || field.FieldType != fieldType || IsModRestricted(field))
                throw new NotSupportedException("Unsupported FieldRef field: " + field);
            for (var type = declaringType; type != null; type = type.BaseType)
            {
                for (var enclosing = type; enclosing != null; enclosing = enclosing.DeclaringType)
                    if (IsModRestricted(enclosing))
                        throw new NotSupportedException("Restricted FieldRef type: " + enclosing);
                if (type == field.DeclaringType) break;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var accessor in field.DeclaringType.GetMethods(flags))
            {
                if (accessor.GetCustomAttribute<PortFieldRefAccessorAttribute>(false)?.FieldName != field.Name ||
                    !accessor.ReturnType.IsByRef || accessor.ReturnType.GetElementType() != fieldType) continue;
                var parameters = accessor.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType == field.DeclaringType)
                    return accessor;
            }
            throw new NotSupportedException("No build-time FieldRef accessor for " + field);
        }

        public static bool HasHooks(MethodBase target)
        {
            lock (Gate) return Targets.ContainsKey(target);
        }

        public static bool HasForeignHooks(MethodBase target, string ownerPrefix)
        {
            lock (Gate) return Targets.TryGetValue(target, out var hooks)
                && hooks.Entries.Any(e => !e.Owner.StartsWith(ownerPrefix, StringComparison.Ordinal));
        }

        internal static IReadOnlyList<MethodBase> GetPatchedMethods()
        {
            lock (Gate) return Array.AsReadOnly(Targets.Keys.ToArray());
        }

        internal static IReadOnlyList<PatchSnapshot> GetPatchSnapshot(MethodBase target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            lock (Gate)
            {
                if (!Targets.TryGetValue(target, out var hooks)) return Array.Empty<PatchSnapshot>();
                return Array.AsReadOnly(hooks.Entries.Select(entry =>
                    new PatchSnapshot(entry.Stage, entry.Owner, entry.Callback, entry.Sequence)).ToArray());
            }
        }

        internal static void Remove(string owner, MethodBase target, MethodInfo patchMethod)
        {
            if (patchMethod == null) throw new ArgumentNullException(nameof(patchMethod));
            RemoveMatching(owner, target, entry => entry.Callback.Method.Equals(patchMethod));
        }

        internal static void Remove(string owner, MethodBase target, Stage stage)
        {
            RemoveMatching(owner, target, entry => stage == Stage.All || entry.Stage == stage);
        }

        private static void RemoveMatching(string owner, MethodBase target, Predicate<Entry> matches)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (target == null) throw new ArgumentNullException(nameof(target));
            lock (Gate)
            {
                if (Targets.TryGetValue(target, out var hooks))
                    RemoveEntries(target, hooks, entry => entry.Owner == owner && matches(entry));
            }
        }

        public static IDisposable Register(string owner, MethodBase target, HookCallback prefix = null,
            HookCallback postfix = null, HookCallback finalizer = null)
            => Register(owner, target, prefix, postfix, finalizer, null);

        internal static IDisposable Register(string owner, MethodBase target, HookCallback prefix,
            HookCallback postfix, HookCallback finalizer, HookCallback transpiler, HookCallback reversePatch = null)
        {
            if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("A mod ID is required.", nameof(owner));
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (transpiler != null) EnsureTranspilerTarget(target);
            var marker = target.GetCustomAttribute<StaticHookTargetAttribute>(false);
            if (marker == null)
                throw new NotSupportedException("No build-time callback entry: " + target.DeclaringType + "." + target.Name);
            var pending = new List<Entry>();
            Add(Stage.Prefix, prefix); Add(Stage.Postfix, postfix); Add(Stage.Finalizer, finalizer);
            Add(Stage.Transpiler, transpiler); Add(Stage.ReversePatch, reversePatch);
            if (pending.Count == 0) throw new ArgumentException("At least one callback is required.");
            lock (Gate)
            {
                if (!Targets.TryGetValue(target, out var hooks)) Targets[target] = hooks = new TargetHooks();
                foreach (var entry in pending) { entry.Sequence = ++sequence; hooks.Entries.Add(entry); }
                UpdateSlot(marker.SlotId, target);
            }
            return new Subscription(target, pending);

            void Add(Stage stage, HookCallback callback)
            {
                if (callback == null) return;
                var fields = stage == Stage.Transpiler || stage == Stage.ReversePatch ? null : Validate(target, callback, stage);
                pending.Add(new Entry { Owner = owner, Stage = stage, Callback = callback, Fields = fields });
            }
        }

        public static void RemoveOwner(string owner)
        {
            lock (Gate)
            {
                foreach (var pair in Targets.ToArray())
                    RemoveEntries(pair.Key, pair.Value, entry => entry.Owner == owner);
            }
        }

        private sealed class Subscription : IDisposable
        {
            private readonly MethodBase target;
            private List<Entry> entries;
            internal Subscription(MethodBase target, List<Entry> entries) { this.target = target; this.entries = entries; }
            public void Dispose()
            {
                lock (Gate)
                {
                    if (entries == null) return;
                    if (Targets.TryGetValue(target, out var hooks))
                        RemoveEntries(target, hooks, entries.Contains);
                    entries = null;
                }
            }
        }

        private static Type ElementType(Type type) => type.IsByRef ? type.GetElementType() : type;
        private static int ArgumentIndex(MethodBase target, string name)
        {
            var parameters = target.GetParameters();
            if (name.StartsWith("__", StringComparison.Ordinal) && int.TryParse(name.Substring(2), out var index))
                return index >= 0 && index < parameters.Length ? index : -1;
            return Array.FindIndex(parameters, p => p.Name == name);
        }

        private static FieldInfo FindField(Type targetType, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            for (var type = targetType; type != null; type = type.BaseType)
            {
                var field = type.GetField(name, flags);
                if (field != null) return field;
            }
            return null;
        }

        private static bool IsModRestricted(MemberInfo member)
        {
            return member.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType.FullName == "ModRestrictedAttribute");
        }

        private static FieldInfo[] Validate(MethodBase target, HookCallback hook, Stage stage)
        {
            var callback = hook.Method;
            var returnType = callback.ReturnType;
            if (returnType != typeof(void) && !(stage == Stage.Prefix && returnType == typeof(bool))
                && !(stage == Stage.Finalizer && returnType == typeof(Exception)))
                throw new NotSupportedException("Unsupported callback return type: " + callback);
            var parameters = callback.GetParameters();
            var fields = new FieldInfo[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                var name = hook.ArgumentName(parameter);
                var type = ElementType(parameter.ParameterType);
                Type source;
                switch (name)
                {
                    case "__instance":
                        if (target.IsStatic) throw new ArgumentException("Static targets have no instance.");
                        source = target.DeclaringType; break;
                    case "__result": source = (target as MethodInfo)?.ReturnType; break;
                    case "__exception": source = typeof(Exception); break;
                    case "__originalMethod": source = target is ConstructorInfo ? typeof(ConstructorInfo) : typeof(MethodBase); break;
                    case "__runOriginal": source = typeof(bool); break;
                    case "__args": source = typeof(object[]); break;
                    case "__state": continue;
                    default:
                        if (name.StartsWith("___", StringComparison.Ordinal))
                        {
                            var field = FindField(target.DeclaringType, name.Substring(3));
                            if (field == null)
                                throw new NotSupportedException("Unsupported callback parameter: " + callback + ": " + name);
                            if (IsModRestricted(target.DeclaringType) || IsModRestricted(field.DeclaringType) || IsModRestricted(field))
                                throw new NotSupportedException("Restricted callback field: " + name);
                            if (!field.IsStatic && target.IsStatic)
                                throw new ArgumentException("Static targets have no instance field: " + name);
                            if (parameter.ParameterType.IsByRef &&
                                (field.IsInitOnly || field.IsLiteral || (!field.IsStatic && target.DeclaringType.IsValueType)))
                                throw new NotSupportedException("Read-only callback field: " + name);
                            fields[i] = field;
                            source = field.FieldType;
                            break;
                        }
                        int index = ArgumentIndex(target, name);
                        if (index < 0) throw new NotSupportedException("Unsupported callback parameter: " + callback + ": " + name);
                        source = ElementType(target.GetParameters()[index].ParameterType); break;
                }
                if (source == null || source == typeof(void) || !type.IsAssignableFrom(source)
                    || (parameter.ParameterType.IsByRef && type != source))
                    throw new ArgumentException("Callback parameter type mismatch: " + callback + ": " + name);
                if (parameter.ParameterType.IsByRef && (name == "__instance" || name == "__originalMethod" || name == "__runOriginal" || name == "__args"))
                    throw new NotSupportedException("Read-only callback context: " + name);
            }
            return fields;
        }

        public static T Invoke<T>(MethodBase target, object instance, object[] arguments, Func<object[], T> original)
            => InvokeCore(target, instance, arguments, original, null);

        public static object Invoke(MethodBase target, object instance, object[] arguments,
            Func<object, object[], object> original)
            => InvokeCore<object>(target, instance, arguments, null, null, original);

        public static bool BeginStaticConstructor(int slot, out object state)
            => BeginConstructor(slot, null, Array.Empty<object>(), out state);

        public static bool BeginConstructor(int slot, object instance, object[] arguments, out object state)
        {
            state = null;
            if (!IsSlotActive(slot)) return true;

            MethodBase target;
            Entry[] snapshot;
            lock (Gate)
            {
                target = slotTargets[slot];
                if (target == null || !Targets.TryGetValue(target, out var hooks)) return true;
                snapshot = SnapshotCallbacks(hooks);
            }
            if (snapshot.Length == 0) return true;

            var invocation = new Invocation(snapshot, target, instance, arguments, null);
            state = invocation;
            try { invocation.RunPrefixes(skipAfterCancellation: !target.IsStatic); }
            catch (Exception error)
            {
                invocation.Error = error;
                return false;
            }
            return invocation.RunOriginal;
        }

        public static void EndStaticConstructor(int slot, object state, Exception error)
        {
            // Begin captures the callback set for the whole call, even if registrations change.
            if (state is Invocation invocation)
            {
                if (error != null) invocation.Error = error;
                if (invocation.Error == null)
                {
                    try { invocation.RunPostfixes(); }
                    catch (Exception caught) { invocation.Error = caught; }
                }
                invocation.RunFinalizers();
            }
            else if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        }

        private static Entry[] SnapshotCallbacks(TargetHooks hooks)
            => hooks == null ? Array.Empty<Entry>() : hooks.Entries.Where(e => e.Stage != Stage.Transpiler && e.Stage != Stage.ReversePatch)
                .OrderByDescending(e => e.Callback.Priority).ThenBy(e => e.Sequence).ToArray();

        private static T InvokeCore<T>(MethodBase target, object instance, object[] arguments,
            Func<object[], T> original, WovenOriginalInvoker woven, Func<object, object[], object> boxedOriginal = null)
        {
            Entry[] snapshot;
            Func<object, object[], object> body;
            lock (Gate)
            {
                Targets.TryGetValue(target, out var hooks);
                body = hooks?.Body;
                snapshot = SnapshotCallbacks(hooks);
            }
            if (snapshot.Length == 0) return RunOriginal();

            object result = default(T);
            if ((woven != null || boxedOriginal != null) && target is MethodInfo targetMethod && targetMethod.ReturnType != typeof(void) &&
                targetMethod.ReturnType.IsValueType)
                result = Array.CreateInstance(targetMethod.ReturnType, 1).GetValue(0);
            var invocation = new Invocation(snapshot, target, instance, arguments, result);
            try
            {
                invocation.RunPrefixes(skipAfterCancellation: true);
                if (invocation.RunOriginal) invocation.Result = RunOriginal();
                invocation.RunPostfixes();
            }
            catch (Exception error) { invocation.Error = error; }
            invocation.RunFinalizers();
            return (T)invocation.Result;

            T RunOriginal()
            {
                var boxedBody = body ?? boxedOriginal;
                if (boxedBody != null) return (T)boxedBody(instance, arguments);
                return woven == null ? original(arguments) : (T)woven(instance, arguments);
            }
        }

        private sealed class Invocation
        {
            private readonly Entry[] snapshot;
            private readonly MethodBase target;
            private readonly object instance;
            private readonly object[] arguments;
            private readonly Dictionary<(string, Type), object> states = new Dictionary<(string, Type), object>();

            public bool RunOriginal { get; private set; } = true;
            public object Result;
            public Exception Error;

            public Invocation(Entry[] snapshot, MethodBase target, object instance, object[] arguments, object result)
            {
                this.snapshot = snapshot.Any(entry => entry.Callback.Before.Length != 0 || entry.Callback.After.Length != 0)
                    ? OrderCallbacks(snapshot) : snapshot;
                this.target = target;
                this.instance = instance;
                this.arguments = arguments;
                Result = result;
            }

            public void RunPrefixes(bool skipAfterCancellation)
            {
                foreach (var entry in snapshot.Where(e => e.Stage == Stage.Prefix))
                {
                    // After cancellation, side-effect-free prefixes can still observe the call.
                    if (skipAfterCancellation && !RunOriginal && (entry.Callback.Method.ReturnType != typeof(void)
                        || entry.Callback.Method.GetParameters().Any(p => p.ParameterType.IsByRef))) continue;
                    if (Call(entry) is bool run && !run) RunOriginal = false;
                }
            }

            public void RunPostfixes()
            {
                foreach (var entry in snapshot.Where(e => e.Stage == Stage.Postfix)) Call(entry);
            }

            public void RunFinalizers()
            {
                foreach (var entry in snapshot.Where(e => e.Stage == Stage.Finalizer))
                {
                    try
                    {
                        var value = Call(entry);
                        if (entry.Callback.Method.ReturnType == typeof(Exception)) Error = (Exception)value;
                    }
                    catch (Exception error) { if (Error == null) Error = error; }
                }
                if (Error != null) ExceptionDispatchInfo.Capture(Error).Throw();
            }

            private object Call(Entry entry)
            {
                var method = entry.Callback.Method;
                var parameters = method.GetParameters();
                var values = new object[parameters.Length];
                var stateKey = (entry.Owner, method.DeclaringType);
                for (int i = 0; i < values.Length; i++)
                {
                    var field = entry.Fields[i];
                    if (field != null)
                    {
                        values[i] = field.GetValue(field.IsStatic ? null : instance);
                        continue;
                    }
                    var parameter = parameters[i];
                    var name = entry.Callback.ArgumentName(parameter);
                    switch (name)
                    {
                        case "__instance": values[i] = instance; break;
                        case "__result": values[i] = Result; break;
                        case "__exception": values[i] = Error; break;
                        case "__originalMethod": values[i] = target; break;
                        case "__runOriginal": values[i] = RunOriginal; break;
                        case "__args": values[i] = arguments; break;
                        case "__state":
                            if (!states.TryGetValue(stateKey, out values[i]))
                            {
                                var type = ElementType(parameter.ParameterType);
                                values[i] = type.IsValueType ? Activator.CreateInstance(type) : null;
                            }
                            break;
                        default: values[i] = arguments[ArgumentIndex(target, name)]; break;
                    }
                }
                object value;
                try { value = method.Invoke(null, values); }
                catch (TargetInvocationException error) when (error.InnerException != null)
                { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
                for (int i = 0; i < values.Length; i++)
                {
                    if (!parameters[i].ParameterType.IsByRef) continue;
                    var field = entry.Fields[i];
                    if (field != null)
                    {
                        field.SetValue(field.IsStatic ? null : instance, values[i]);
                        continue;
                    }
                    var name = entry.Callback.ArgumentName(parameters[i]);
                    switch (name)
                    {
                        case "__result": Result = values[i]; break;
                        case "__exception": Error = (Exception)values[i]; break;
                        case "__state": states[stateKey] = values[i]; break;
                        default: arguments[ArgumentIndex(target, name)] = values[i]; break;
                    }
                }
                return value;
            }
        }

        private static Entry[] OrderCallbacks(Entry[] priorityOrder)
        {
            var result = new List<Entry>(priorityOrder.Length);
            foreach (var stage in new[] { Stage.Prefix, Stage.Postfix, Stage.Finalizer })
            {
                var remaining = priorityOrder.Where(entry => entry.Stage == stage).ToList();
                while (remaining.Count != 0)
                {
                    int next = remaining.FindIndex(entry => !remaining.Any(other => MustRunBefore(other, entry)));
                    // For contradictory constraints, break the cycle by priority and registration order.
                    if (next < 0) next = 0;
                    result.Add(remaining[next]);
                    remaining.RemoveAt(next);
                }
            }
            return result.ToArray();
        }

        private static bool MustRunBefore(Entry first, Entry second)
        {
            if (first == second) return false;
            string firstId = first.Callback.OwnerId ?? first.Owner;
            string secondId = second.Callback.OwnerId ?? second.Owner;
            return firstId != secondId &&
                (first.Callback.Before.Contains(secondId, StringComparer.Ordinal) ||
                 second.Callback.After.Contains(firstId, StringComparer.Ordinal));
        }
    }
}
