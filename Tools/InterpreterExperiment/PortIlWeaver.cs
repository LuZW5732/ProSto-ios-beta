using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Pdb;
using dnlib.DotNet.Writer;

public sealed class WeaveReport
{
    public int WovenMethods { get; internal set; }
    public int FieldRefAccessors { get; internal set; }
    public int NextSlot { get; internal set; }
}

public static class PortIlWeaver
{
    private const string RuntimeNamespace = "ProbablyStolen.Port.Mods.";
    private const string HookAttribute = RuntimeNamespace + "StaticHookTargetAttribute";
    private const string FieldAttribute = RuntimeNamespace + "PortFieldRefAccessorAttribute";

    private static readonly HashSet<string> ExcludedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "PortHarmonyHooks", "PortInterpretedMods", "PortModPackages", "PortTranspilerProbe",
        "ProStoProbeHost", "AOTGenericReferences", "PortGeneratedFieldRefs"
    };

    public static WeaveReport WeaveAssembly(string assemblyPath, string[] searchDirs = null, int startSlot = 0)
    {
        assemblyPath = Path.GetFullPath(assemblyPath);
        var resolver = new AssemblyResolver();
        var context = new ModuleContext(resolver);
        resolver.DefaultModuleContext = context;
        resolver.PreSearchPaths.Add(Path.GetDirectoryName(assemblyPath));
        foreach (string dir in searchDirs ?? Array.Empty<string>())
            resolver.PreSearchPaths.Add(Path.GetFullPath(dir));

        // Load from bytes so the input is closed and can be replaced on Windows.
        var options = new ModuleCreationOptions(context) { TryToLoadPdbFromDisk = false };
        string pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        if (File.Exists(pdbPath)) options.PdbFileOrData = File.ReadAllBytes(pdbPath);
        try
        {
            using (var module = ModuleDefMD.Load(File.ReadAllBytes(assemblyPath), options))
            {
                var report = new WeaveReport();
                var runtime = new RuntimeReferences(module, resolver);
                var types = module.GetTypes().Where(IsEligibleType).ToArray();
                int existingMaxSlot = ExistingSlots(module).DefaultIfEmpty(-1).Max();
                int slot = Math.Max(startSlot, checked(existingMaxSlot + 1));

                foreach (var type in types)
                {
                    var restrictedAccessors = new HashSet<MethodDef>(type.Properties.Where(IsExcludedMember)
                        .SelectMany(property => property.GetMethods.Concat(property.SetMethods).Concat(property.OtherMethods)));
                    foreach (var method in type.Methods.ToArray())
                    {
                        if (restrictedAccessors.Contains(method) || !IsEligibleMethod(method)) continue;
                        int bodyStart = method.IsInstanceConstructor ? ConstructorBodyStart(method) : 0;
                        if (bodyStart < 0) continue;
                        int methodSlot = slot;
                        slot = checked(slot + 1);
                        if (method.IsConstructor) WeaveConstructor(method, methodSlot, runtime, bodyStart);
                        else WeaveMethod(method, methodSlot, runtime);
                        report.WovenMethods++;
                    }
                    if (IsClosureType(type) || !type.IsClass || type.IsValueType || type.IsInterface || type.IsDelegate) continue;
                    report.FieldRefAccessors += AddFieldAccessors(type, runtime);
                }

                if (report.WovenMethods != 0 || report.FieldRefAccessors != 0)
                    WriteAssembly(module, assemblyPath, pdbPath);
                report.NextSlot = slot;
                return report;
            }
        }
        finally
        {
            resolver.Clear();
        }
    }

    internal static int[] ReadExistingSlots(string assemblyPath)
    {
        using (var module = ModuleDefMD.Load(assemblyPath, new ModuleCreationOptions { TryToLoadPdbFromDisk = false }))
            return ExistingSlots(module).ToArray();
    }

    private static IEnumerable<int> ExistingSlots(ModuleDef module) => module.GetTypes()
        .SelectMany(type => type.Methods)
        .Select(method => method.CustomAttributes.Find(HookAttribute))
        .Where(marker => marker?.ConstructorArguments.Count == 1)
        .Select(marker => (int)marker.ConstructorArguments[0].Value)
        .Where(slot => slot >= 0);

    private static bool IsEligibleType(TypeDef type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            string ns = current.Namespace;
            if (current.IsGlobalModuleType || current.HasGenericParameters || IsExcludedMember(current, IsClosureType(current)) ||
                current.CustomAttributes.IsDefined("System.Runtime.CompilerServices.IsByRefLikeAttribute") ||
                ExcludedTypes.Contains(current.Name) || ns.StartsWith("ProbablyStolen.Port", StringComparison.Ordinal) ||
                ns.StartsWith("HarmonyLib", StringComparison.Ordinal) || ns.StartsWith("DseCecil", StringComparison.Ordinal) ||
                ns.StartsWith("HybridCLR", StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool IsClosureType(TypeDef type) =>
        type.IsNested && (type.Name == "<>c" || type.Name.String.StartsWith("<>c__DisplayClass", StringComparison.Ordinal));

    private static bool IsExcludedMember(IMemberDef member) => IsExcludedMember(member, false);

    private static bool IsExcludedMember(IMemberDef member, bool allowCompilerGenerated)
    {
        string name = member.Name;
        return member.CustomAttributes.IsDefined("ModRestrictedAttribute") ||
            (allowCompilerGenerated
                ? name.Contains("__PortOrig_") || name.Contains("__PortInvoke_") ||
                    name.StartsWith("<__PortFieldRefAotReferences_", StringComparison.Ordinal)
                : name.StartsWith("<", StringComparison.Ordinal) ||
                    member.CustomAttributes.IsDefined("System.Runtime.CompilerServices.CompilerGeneratedAttribute"));
    }

    private static bool IsEligibleMethod(MethodDef method)
    {
        bool inClosure = IsClosureType(method.DeclaringType);
        string name = method.Name;
        int lambdaMarker = name.IndexOf(">b__", StringComparison.Ordinal);
        bool isLambda = inClosure && !method.IsSpecialName && name.StartsWith("<", StringComparison.Ordinal) &&
            lambdaMarker > 1 && lambdaMarker + ">b__".Length < name.Length;
        if ((inClosure && !isLambda) || IsExcludedMember(method, isLambda) || method.CustomAttributes.IsDefined(HookAttribute) ||
            method.CustomAttributes.IsDefined(FieldAttribute) || method.IsAbstract ||
            method.IsPinvokeImpl || method.IsInternalCall || !method.IsIL || !method.IsManaged ||
            !method.HasBody || method.HasGenericParameters || !method.MethodSig.IsDefault)
            return false;
        if (method.IsInstanceConstructor)
            return !method.IsStatic && method.MethodSig.HasThis && !method.MethodSig.ExplicitThis &&
                method.DeclaringType.IsClass && !method.DeclaringType.IsValueType && !method.DeclaringType.IsDelegate &&
                method.ReturnType.ElementType == ElementType.Void &&
                method.MethodSig.Params.All(parameter => IsSupportedType(parameter, allowByRef: true));
        if (method.IsConstructor)
            return method.IsStaticConstructor && method.IsStatic && !method.MethodSig.HasThis &&
                method.MethodSig.Params.Count == 0 && method.ReturnType.ElementType == ElementType.Void &&
                method.Body.Instructions.Count != 0;
        if (!IsSupportedType(method.ReturnType, allowByRef: false)) return false;
        return method.MethodSig.Params.All(parameter => IsSupportedType(parameter, allowByRef: true));
    }

    private static bool IsSupportedType(TypeSig type, bool allowByRef)
    {
        type = type.RemovePinnedAndModifiers();
        switch (type.ElementType)
        {
            case ElementType.Ptr:
            case ElementType.FnPtr:
            case ElementType.TypedByRef:
            case ElementType.Var:
            case ElementType.MVar:
                return false;
            case ElementType.ByRef:
                return allowByRef && IsSupportedType(type.Next, allowByRef: false);
            case ElementType.Array:
            case ElementType.SZArray:
                return IsSupportedType(type.Next, allowByRef: false);
        }
        if (type is GenericInstSig generic)
            return IsSupportedType(generic.GenericType, allowByRef: false) &&
                generic.GenericArguments.All(argument => IsSupportedType(argument, allowByRef: false));
        if (type is ValueTypeSig value)
        {
            if (value.TypeDefOrRef.FullName == "System.Span`1" ||
                value.TypeDefOrRef.FullName == "System.ReadOnlySpan`1") return false;
            var definition = value.TypeDefOrRef.ResolveTypeDef();
            // An unknown value type cannot be proven safe to box.
            return definition != null &&
                !definition.CustomAttributes.IsDefined("System.Runtime.CompilerServices.IsByRefLikeAttribute");
        }
        return true;
    }

    private static int AddFieldAccessors(TypeDef type, RuntimeReferences runtime)
    {
        var existing = new HashSet<string>(type.Methods.Select(method => method.CustomAttributes.Find(FieldAttribute))
            .Where(attribute => attribute != null).Select(attribute => attribute.ConstructorArguments[0].Value.ToString()),
            StringComparer.Ordinal);
        int index = 0;
        int added = 0;
        var aotTypes = new Dictionary<string, TypeSig>(StringComparer.Ordinal);
        foreach (var field in type.Fields)
        {
            var fieldType = field.FieldType.RemovePinnedAndModifiers();
            if (field.IsStatic || field.IsInitOnly || field.IsLiteral || field.CustomAttributes.IsDefined("ModRestrictedAttribute") ||
                !IsSupportedType(fieldType, allowByRef: false) || existing.Contains(field.Name)) continue;
            string name;
            do { name = "__PortFieldRef_" + index++; }
            while (type.Methods.Any(method => method.Name == name));
            var accessor = NewMethod(type, name, MethodSig.CreateStatic(new ByRefSig(fieldType), type.ToTypeSig()),
                MethodAttributes.Public | MethodAttributes.Static);
            var marker = new CustomAttribute(runtime.FieldMarker);
            marker.ConstructorArguments.Add(new CAArgument(runtime.String, new UTF8String(field.Name)));
            accessor.CustomAttributes.Add(marker);
            var il = new Emitter(accessor.Body);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Ret);
            aotTypes[fieldType.FullName] = fieldType;
            added++;
        }

        if (aotTypes.Count != 0 && runtime.FieldRefAccess != null)
            AddFieldRefAotReferences(type, aotTypes.Values, runtime);
        return added;
    }

    private static void AddFieldRefAotReferences(TypeDef type, IEnumerable<TypeSig> fieldTypes, RuntimeReferences runtime)
    {
        // The player linker preserves Assembly-CSharp. These closed generic call sites let IL2CPP
        // generate byref delegate invokers for fields that only interpreted Workshop IL calls.
        int index = 0;
        string name;
        do { name = "<__PortFieldRefAotReferences_" + index++ + ">"; }
        while (type.Methods.Any(method => method.Name == name));
        var method = NewMethod(type, name, MethodSig.CreateStatic(type.Module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);
        var il = new Emitter(method.Body);
        foreach (var fieldType in fieldTypes)
        {
            var instantiation = new GenericInstMethodSig(type.ToTypeSig(), fieldType);
            var access = new MethodSpecUser(runtime.FieldRefAccess, instantiation);
            var delegateType = new TypeSpecUser(new GenericInstSig(new ClassSig(runtime.FieldRefDelegate),
                type.ToTypeSig(), fieldType));
            var invoke = new MemberRefUser(type.Module, "Invoke",
                MethodSig.CreateInstance(new ByRefSig(new GenericVar(1)), new GenericVar(0)), delegateType);
            il.Emit(OpCodes.Ldstr, "");
            il.Emit(OpCodes.Call, access);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, invoke);
            il.Emit(OpCodes.Pop);
        }
        il.Emit(OpCodes.Ret);
    }

    private static MethodDef NewMethod(TypeDef type, string name, MethodSig sig, MethodAttributes flags)
    {
        var method = new MethodDefUser(name, sig, MethodImplAttributes.IL | MethodImplAttributes.Managed,
            flags | MethodAttributes.HideBySig) { Body = new CilBody { InitLocals = true } };
        var compilerGenerated = type.Module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "CompilerGeneratedAttribute");
        var marker = new MemberRefUser(type.Module, ".ctor", MethodSig.CreateInstance(type.Module.CorLibTypes.Void), compilerGenerated);
        method.CustomAttributes.Add(new CustomAttribute(marker));
        type.Methods.Add(method);
        return method;
    }

    private static void MarkHookTarget(MethodDef method, int slot, RuntimeReferences runtime)
    {
        var marker = new CustomAttribute(runtime.HookMarker);
        marker.ConstructorArguments.Add(new CAArgument(runtime.Int32, slot));
        method.CustomAttributes.Add(marker);
    }

    private static int ConstructorBodyStart(MethodDef method)
    {
        var instructions = method.Body.Instructions;
        var type = method.DeclaringType;
        var comparer = new SigComparer();
        int depth = 0, start = -1;
        bool receiver = false;
        for (int index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (instruction.OpCode.Code == Code.Jmp) return -1;
            if (instruction.OpCode.Code == Code.Call && instruction.Operand is IMethod called &&
                called.Name == ".ctor" && (comparer.Equals(called.DeclaringType, type) ||
                    comparer.Equals(called.DeclaringType, type.BaseType)))
            {
                if (start >= 0 || !receiver || !called.MethodSig.HasThis || !called.MethodSig.IsDefault ||
                    depth != called.MethodSig.Params.Count + 1) return -1;
                start = index + 1;
            }
            if (start >= 0) continue;
            if (instruction.OpCode.FlowControl != FlowControl.Next && instruction.OpCode.FlowControl != FlowControl.Call &&
                instruction.OpCode.FlowControl != FlowControl.Meta) return -1;
            if (instruction.OpCode.Code == Code.Tailcall || instruction.OpCode.Code == Code.Starg ||
                instruction.OpCode.Code == Code.Starg_S) return -1;
            instruction.CalculateStackUsage(out int pushes, out int pops);
            if (pops < 0 || pops > depth) return -1;
            if (depth == pops)
                receiver = instruction.OpCode.Code == Code.Ldarg_0 ||
                    (instruction.IsLdarg() && instruction.Operand == method.Parameters[0]);
            depth += pushes - pops;
        }
        if (start < 0 || start >= instructions.Count) return -1;
        var prologue = new HashSet<Instruction>(instructions.Take(start));
        foreach (var handler in method.Body.ExceptionHandlers)
            if (prologue.Contains(handler.TryStart) || prologue.Contains(handler.HandlerStart) ||
                prologue.Contains(handler.FilterStart)) return -1;
        foreach (var instruction in instructions.Skip(start))
            if ((instruction.Operand is Instruction target && prologue.Contains(target)) ||
                (instruction.Operand is IList<Instruction> targets && targets.Any(prologue.Contains))) return -1;
        return start;
    }

    private static void WeaveConstructor(MethodDef method, int slot, RuntimeReferences runtime, int bodyStart)
    {
        MarkHookTarget(method, slot, runtime);
        var body = method.Body;
        body.SimplifyMacros(method.Parameters);
        body.SimplifyBranches();
        var instructions = body.Instructions;
        var original = instructions.ToArray();
        var il = new Emitter(body);
        var state = il.Local(runtime.Object);
        var error = il.Local(runtime.Exception.ToTypeSig());
        var end = Instruction.Create(OpCodes.Nop);
        var parameters = method.Parameters.Where(parameter => parameter.IsNormalMethodParameter).ToArray();
        var enter = Instruction.Create(OpCodes.Nop);
        Local args = null;

        instructions.Clear();
        foreach (var instruction in original.Take(bodyStart)) il.Mark(instruction);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, error);
        if (method.IsInstanceConstructor)
        {
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stloc, state);
            il.Int(slot);
            il.Emit(OpCodes.Call, runtime.IsSlotActive);
            il.Emit(OpCodes.Brfalse, enter);
            args = EmitArguments(il, parameters, runtime);
            il.Int(slot);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, args);
            il.Emit(OpCodes.Ldloca, state);
            il.Emit(OpCodes.Call, runtime.BeginConstructor);
            EmitArgumentChanges(il, parameters, args, false);
        }
        else
        {
            il.Int(slot);
            il.Emit(OpCodes.Ldloca, state);
            il.Emit(OpCodes.Call, runtime.BeginStaticConstructor);
        }
        il.Emit(OpCodes.Brfalse, end);
        il.Mark(enter);
        var tryStart = il.Emit(OpCodes.Nop);

        // Preserve instruction identities for branches, exception regions and debug info.
        foreach (var instruction in original.Skip(bodyStart))
        {
            switch (instruction.OpCode.Code)
            {
                case Code.Ret:
                    instruction.OpCode = OpCodes.Leave;
                    instruction.Operand = end;
                    break;
                case Code.Tailcall:
                    // Remove tail. while leaving any other call prefixes adjacent to the call.
                    var removed = instruction;
                    for (int i = instructions.Count - 1; instructions[i].OpCode.OpCodeType == OpCodeType.Prefix; i--)
                    {
                        var prefix = instructions[i];
                        removed.OpCode = prefix.OpCode;
                        removed.Operand = prefix.Operand;
                        removed = prefix;
                    }
                    removed.OpCode = OpCodes.Nop;
                    removed.Operand = null;
                    break;
                case Code.Jmp:
                    // A static constructor has no arguments and returns void.
                    instruction.OpCode = OpCodes.Call;
                    il.Mark(instruction);
                    il.Emit(OpCodes.Leave, end);
                    continue;
            }
            il.Mark(instruction);
        }

        // An open-ended original region ended at the old end of the method.
        var boundary = il.Emit(OpCodes.Leave, end);
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.TryEnd == null) handler.TryEnd = boundary;
            if (handler.HandlerEnd == null) handler.HandlerEnd = boundary;
        }
        var catchStart = il.Emit(OpCodes.Stloc, error);
        if (args != null)
        {
            var handled = Instruction.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldloc, state);
            il.Emit(OpCodes.Brtrue, handled);
            il.Emit(OpCodes.Rethrow);
            il.Mark(handled);
        }
        il.Emit(OpCodes.Leave, end);
        il.Mark(end);
        if (args != null)
        {
            var active = Instruction.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldloc, state);
            il.Emit(OpCodes.Brtrue, active);
            il.Emit(OpCodes.Ret);
            il.Mark(active);
            for (int index = 0; index < parameters.Length; index++)
            {
                var parameter = parameters[index];
                if (!NeedsWriteBack(parameter)) continue;
                var element = parameter.Type.RemovePinnedAndModifiers().Next.RemovePinnedAndModifiers();
                il.Emit(OpCodes.Ldloc, args);
                il.Int(index);
                il.Emit(OpCodes.Ldarg, parameter);
                il.Emit(OpCodes.Ldobj, element.ToTypeDefOrRef());
                il.Box(element);
                il.Emit(OpCodes.Stelem_Ref);
            }
        }
        var finish = il.Emit(OpCodes.Nop);
        il.Int(slot);
        il.Emit(OpCodes.Ldloc, state);
        il.Emit(OpCodes.Ldloc, error);
        il.Emit(OpCodes.Call, runtime.EndStaticConstructor);
        if (args != null && parameters.Any(NeedsWriteBack))
            il.Finally(finish, () => EmitArgumentChanges(il, parameters, args, true));
        il.Emit(OpCodes.Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart, TryEnd = catchStart,
            HandlerStart = catchStart, HandlerEnd = end, CatchType = runtime.Exception
        });
        body.OptimizeBranches();
    }

    private static void WeaveMethod(MethodDef method, int slot, RuntimeReferences runtime)
    {
        var type = method.DeclaringType;
        MarkHookTarget(method, slot, runtime);

        var original = NewMethod(type, method.Name + "__PortOrig_" + slot, method.MethodSig.Clone(),
            MethodAttributes.Private | (method.IsStatic ? MethodAttributes.Static : 0));
        // Transfer the original body as a unit so branch targets, locals, EH and sequence points
        // keep their identities. Explicit argument operands are owned by the sibling now.
        original.Body = method.Body;
        foreach (var instruction in original.Body.Instructions)
            if (instruction.Operand is Parameter parameter)
                instruction.Operand = original.Parameters[parameter.Index];
        method.Body = new CilBody { InitLocals = true };

        var invoker = NewMethod(type, method.Name + "__PortInvoke_" + slot,
            MethodSig.CreateStatic(runtime.Object, runtime.Object, runtime.ObjectArray),
            MethodAttributes.Private | MethodAttributes.Static);
        var cache = new FieldDefUser(method.Name + "__PortInvoker_" + slot, new FieldSig(runtime.InvokerType),
            FieldAttributes.Private | FieldAttributes.Static);
        type.Fields.Add(cache);
        var parameters = method.Parameters.Where(parameter => parameter.IsNormalMethodParameter).ToArray();
        EmitInvoker(invoker, original, parameters);
        EmitWrapper(method, original, invoker, cache, parameters, slot, runtime);
    }

    private static void EmitInvoker(MethodDef invoker, MethodDef original, Parameter[] parameters)
    {
        var il = new Emitter(invoker.Body);
        var byRefs = new Local[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            if (!(parameters[i].Type.RemovePinnedAndModifiers() is ByRefSig reference)) continue;
            byRefs[i] = il.Local(reference.Next.RemovePinnedAndModifiers());
            il.Emit(OpCodes.Ldarg_1);
            il.Int(i);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Cast(byRefs[i].Type);
            il.Emit(OpCodes.Stloc, byRefs[i]);
        }

        var result = il.Local(invoker.ReturnType);
        bool writeBack = parameters.Any(NeedsWriteBack);
        var start = il.Emit(OpCodes.Nop);
        var type = original.DeclaringType;
        if (!original.IsStatic)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(type.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, type);
        }
        for (int i = 0; i < parameters.Length; i++)
        {
            if (byRefs[i] != null) il.Emit(OpCodes.Ldloca, byRefs[i]);
            else
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Int(i);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Cast(parameters[i].Type);
            }
        }
        il.Emit(OpCodes.Call, original);
        if (original.ReturnType.RemovePinnedAndModifiers().ElementType == ElementType.Void)
            il.Emit(OpCodes.Ldnull);
        else il.Box(original.ReturnType);
        il.Emit(OpCodes.Stloc, result);
        if (writeBack)
        {
            il.Finally(start, () =>
            {
                for (int i = 0; i < parameters.Length; i++)
                {
                    if (!NeedsWriteBack(parameters[i])) continue;
                    il.Emit(OpCodes.Ldarg_1);
                    il.Int(i);
                    il.Emit(OpCodes.Ldloc, byRefs[i]);
                    il.Box(byRefs[i].Type);
                    il.Emit(OpCodes.Stelem_Ref);
                }
            });
        }
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
    }

    private static bool NeedsWriteBack(Parameter parameter) =>
        parameter.Type.RemovePinnedAndModifiers() is ByRefSig &&
        (parameter.ParamDef?.IsIn != true || parameter.ParamDef.IsOut);

    private static void EmitArgumentChanges(Emitter il, Parameter[] parameters, Local args, bool referencesOnly)
    {
        for (int index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            var type = parameter.Type.RemovePinnedAndModifiers();
            bool byRef = type is ByRefSig;
            if (byRef ? !NeedsWriteBack(parameter) : referencesOnly) continue;
            if (byRef)
            {
                type = type.Next.RemovePinnedAndModifiers();
                il.Emit(OpCodes.Ldarg, parameter);
            }
            il.Emit(OpCodes.Ldloc, args);
            il.Int(index);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Cast(type);
            if (byRef) il.Emit(OpCodes.Stobj, type.ToTypeDefOrRef());
            else il.Emit(OpCodes.Starg, parameter);
        }
    }

    private static Local EmitArguments(Emitter il, Parameter[] parameters, RuntimeReferences runtime)
    {
        var args = il.Local(runtime.ObjectArray);
        il.Int(parameters.Length);
        il.Emit(OpCodes.Newarr, runtime.Object.TypeDefOrRef);
        il.Emit(OpCodes.Stloc, args);
        for (int i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            il.Emit(OpCodes.Ldloc, args);
            il.Int(i);
            if (parameter.Type.RemovePinnedAndModifiers() is ByRefSig reference)
            {
                var element = reference.Next.RemovePinnedAndModifiers();
                if (parameter.ParamDef?.IsOut == true && !parameter.ParamDef.IsIn)
                {
                    if (element.IsValueType)
                    {
                        var initial = il.Local(element);
                        il.Emit(OpCodes.Ldloca, initial);
                        il.Emit(OpCodes.Initobj, element.ToTypeDefOrRef());
                        il.Emit(OpCodes.Ldloc, initial);
                        il.Box(element);
                    }
                    else il.Emit(OpCodes.Ldnull);
                }
                else
                {
                    il.Emit(OpCodes.Ldarg, parameter);
                    il.Emit(OpCodes.Ldobj, element.ToTypeDefOrRef());
                    il.Box(element);
                }
            }
            else
            {
                il.Emit(OpCodes.Ldarg, parameter);
                il.Box(parameter.Type);
            }
            il.Emit(OpCodes.Stelem_Ref);
        }
        return args;
    }

    private static void EmitWrapper(MethodDef method, MethodDef original, MethodDef invoker, FieldDef cache,
        Parameter[] parameters, int slot, RuntimeReferences runtime)
    {
        var il = new Emitter(method.Body);
        var slow = Instruction.Create(OpCodes.Nop);
        il.Int(slot);
        il.Emit(OpCodes.Call, runtime.IsSlotActive);
        il.Emit(OpCodes.Brtrue, slow);
        foreach (var parameter in method.Parameters) il.Emit(OpCodes.Ldarg, parameter);
        il.Emit(OpCodes.Call, original);
        il.Emit(OpCodes.Ret);
        il.Mark(slow);
        var args = EmitArguments(il, parameters, runtime);

        var type = method.DeclaringType;
        bool boxedReceiver = !method.IsStatic && type.IsValueType;
        const string readOnly = "System.Runtime.CompilerServices.IsReadOnlyAttribute";
        bool writeBackReceiver = boxedReceiver && !type.CustomAttributes.IsDefined(readOnly) &&
            !method.CustomAttributes.IsDefined(readOnly);
        Local receiver = null;
        if (boxedReceiver)
        {
            receiver = il.Local(runtime.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldobj, type);
            il.Emit(OpCodes.Box, type);
            il.Emit(OpCodes.Stloc, receiver);
        }
        var getInvoker = Instruction.Create(OpCodes.Nop);
        var candidate = il.Local(runtime.InvokerType);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, cache);
        il.Emit(OpCodes.Stloc, candidate);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Brtrue, getInvoker);
        il.Emit(OpCodes.Ldsflda, cache);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, invoker);
        il.Emit(OpCodes.Newobj, runtime.InvokerConstructor);
        il.Emit(OpCodes.Call, runtime.PublishInvoker);
        il.Emit(OpCodes.Stloc, candidate);
        il.Mark(getInvoker);

        var result = il.Local(runtime.Object);
        var start = il.Emit(OpCodes.Nop);
        il.Int(slot);
        il.Emit(OpCodes.Ldtoken, method);
        il.Emit(OpCodes.Ldtoken, type);
        if (boxedReceiver) il.Emit(OpCodes.Ldloc, receiver);
        else il.Emit(method.IsStatic ? OpCodes.Ldnull : OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, args);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Call, runtime.InvokeWoven);
        il.Emit(OpCodes.Stloc, result);
        if (writeBackReceiver || parameters.Any(NeedsWriteBack))
        {
            il.Finally(start, () =>
            {
                if (writeBackReceiver)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, receiver);
                    il.Emit(OpCodes.Unbox_Any, type);
                    il.Emit(OpCodes.Stobj, type);
                }
                EmitArgumentChanges(il, parameters, args, true);
            });
        }
        if (method.ReturnType.RemovePinnedAndModifiers().ElementType != ElementType.Void)
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Cast(method.ReturnType);
        }
        il.Emit(OpCodes.Ret);
    }

    private static void WriteAssembly(ModuleDefMD module, string assemblyPath, string pdbPath)
    {
        string staging = assemblyPath + "." + Guid.NewGuid().ToString("N");
        string stagedPdb = staging + ".pdb";
        var options = new ModuleWriterOptions(module);
        // Preserving the old method and field RIDs would insert pointer tables. Portable
        // PDB readers reject those tables, so let dnlib remap tokens in the DLL and PDB.
        options.MetadataOptions.Flags |= MetadataFlags.PreserveStringsOffsets | MetadataFlags.PreserveUSOffsets |
            MetadataFlags.PreserveBlobOffsets | MetadataFlags.PreserveExtraSignatureData;
        if (module.PdbState != null)
        {
            if (module.PdbState.PdbFileKind == PdbFileKind.WindowsPDB)
                module.PdbState.PdbFileKind = PdbFileKind.PortablePDB;
            options.WritePdb = true;
            options.PdbFileName = stagedPdb;
            options.PdbFileNameInDebugDirectory = Path.GetFileName(pdbPath);
        }
        else if (File.Exists(pdbPath))
            throw new InvalidDataException("Cannot preserve symbols for " + assemblyPath);

        try
        {
            module.Write(staging, options);
            File.Replace(staging, assemblyPath, null);
            if (File.Exists(stagedPdb))
            {
                if (File.Exists(pdbPath)) File.Replace(stagedPdb, pdbPath, null);
                else File.Move(stagedPdb, pdbPath);
            }
        }
        finally
        {
            File.Delete(staging);
            File.Delete(stagedPdb);
        }
    }

    private sealed class RuntimeReferences
    {
        public readonly CorLibTypeSig Object, Int32, String;
        public readonly SZArraySig ObjectArray;
        public readonly ClassSig InvokerType;
        public readonly ICustomAttributeType HookMarker, FieldMarker;
        public readonly IMethod IsSlotActive, InvokeWoven, PublishInvoker, InvokerConstructor;
        public readonly IMethod BeginStaticConstructor, BeginConstructor, EndStaticConstructor;
        public readonly ITypeDefOrRef Exception;
        public readonly IMethodDefOrRef FieldRefAccess;
        public readonly ITypeDefOrRef FieldRefDelegate;

        public RuntimeReferences(ModuleDef module, AssemblyResolver resolver)
        {
            var importer = new Importer(module, ImporterOptions.TryToUseTypeDefs);
            const string hooks = RuntimeNamespace + "StaticModHooks";
            var runtimeType = module.Find(hooks, false);
            if (runtimeType == null)
            {
                var leaf = module.GetAssemblyRefs().FirstOrDefault(reference => reference.Name == "PortModRuntime") ??
                    new AssemblyRefUser(new AssemblyNameInfo("PortModRuntime"));
                runtimeType = resolver.Resolve(leaf, module)?.Find(hooks, false);
            }
            // Retain support for standalone fixtures that reference a combined runtime and Harmony ABI.
            if (runtimeType == null)
            {
                foreach (var reference in module.GetAssemblyRefs())
                {
                    runtimeType = resolver.Resolve(reference, module)?.Find(hooks, false);
                    if (runtimeType != null) break;
                }
            }
            if (runtimeType == null) throw new InvalidDataException("StaticModHooks is missing from the player assembly and its references.");
            var invoker = runtimeType.NestedTypes.Single(type => type.Name == "WovenOriginalInvoker");
            Object = module.CorLibTypes.Object;
            Int32 = module.CorLibTypes.Int32;
            String = module.CorLibTypes.String;
            ObjectArray = new SZArraySig(Object);
            InvokerType = new ClassSig(importer.Import(invoker));
            HookMarker = Marker(HookAttribute, ElementType.I4);
            FieldMarker = Marker(FieldAttribute, ElementType.String);
            IsSlotActive = importer.Import(runtimeType.FindMethod("IsSlotActive"));
            InvokeWoven = importer.Import(runtimeType.FindMethod("InvokeWoven"));
            BeginStaticConstructor = importer.Import(runtimeType.FindMethod("BeginStaticConstructor"));
            BeginConstructor = importer.Import(runtimeType.FindMethod("BeginConstructor"));
            var endStaticConstructor = runtimeType.FindMethod("EndStaticConstructor");
            EndStaticConstructor = importer.Import(endStaticConstructor);
            Exception = importer.Import(endStaticConstructor.MethodSig.Params[2].ToTypeDefOrRef());
            PublishInvoker = importer.Import(runtimeType.FindMethod("PublishWovenInvoker"));
            InvokerConstructor = importer.Import(invoker.FindMethod(".ctor"));

            var harmony = module.GetAssemblyRefs().FirstOrDefault(reference => reference.Name == "0Harmony");
            var accessTools = harmony == null ? null : resolver.Resolve(harmony, module)?.Find("HarmonyLib.AccessTools", false);
            var fieldRef = accessTools?.NestedTypes.FirstOrDefault(type => type.Name == "FieldRef`2");
            var fieldRefMethod = accessTools?.Methods.FirstOrDefault(method => method.Name == "FieldRefAccess" &&
                method.GenericParameters.Count == 2 && method.MethodSig.Params.Count == 1 &&
                method.MethodSig.Params[0].ElementType == ElementType.String);
            if (fieldRef != null && fieldRefMethod != null)
            {
                FieldRefDelegate = importer.Import(fieldRef);
                FieldRefAccess = (IMethodDefOrRef)importer.Import(fieldRefMethod);
            }
            else if (module.Find("PortHarmonyHooks", false) != null)
                throw new InvalidDataException("The player 0Harmony.dll with the FieldRef ABI could not be resolved.");

            ICustomAttributeType Marker(string name, ElementType argument)
            {
                var attribute = runtimeType.Module.Find(name, false);
                var ctor = attribute.Methods.Single(method => method.IsInstanceConstructor &&
                    method.MethodSig.Params.Count == 1 && method.MethodSig.Params[0].ElementType == argument);
                return (ICustomAttributeType)importer.Import(ctor);
            }
        }
    }

    private sealed class Emitter
    {
        private readonly CilBody body;
        public Emitter(CilBody body) { this.body = body; }
        public void Mark(Instruction instruction) => body.Instructions.Add(instruction);
        public Instruction Emit(OpCode code, object operand = null)
        {
            var instruction = new Instruction(code, operand);
            Mark(instruction);
            return instruction;
        }
        public void Int(int value) => Mark(Instruction.CreateLdcI4(value));
        public Local Local(TypeSig type)
        {
            var local = new Local(type);
            body.Variables.Add(local);
            return local;
        }
        public void Box(TypeSig type)
        {
            type = type.RemovePinnedAndModifiers();
            if (type.IsValueType) Emit(OpCodes.Box, type.ToTypeDefOrRef());
        }
        public void Cast(TypeSig type)
        {
            type = type.RemovePinnedAndModifiers();
            Emit(type.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, type.ToTypeDefOrRef());
        }
        public void Finally(Instruction start, Action writeBack)
        {
            var end = Instruction.Create(OpCodes.Nop);
            Emit(OpCodes.Leave, end);
            var handler = Emit(OpCodes.Nop);
            writeBack();
            Emit(OpCodes.Endfinally);
            Mark(end);
            body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = start, TryEnd = handler, HandlerStart = handler, HandlerEnd = end
            });
        }
    }
}
