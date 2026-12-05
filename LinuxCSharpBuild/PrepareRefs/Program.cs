using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

if (args.Length >= 3 && args[0] == "--check-compat")
{
    return CheckCompat(args[1], args[2]);
}

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: PrepareRefs <managedDir> <outRefDir>");
    return 1;
}

string managedDir = Path.GetFullPath(args[0]);
string outDir = Path.GetFullPath(args[1]);
Directory.CreateDirectory(outDir);

PatchMscorlib(Path.Combine(managedDir, "mscorlib.dll"), Path.Combine(outDir, "mscorlib.dll"));
PatchUnityCore(
    Path.Combine(managedDir, "UnityEngine.CoreModule.dll"),
    Path.Combine(outDir, "UnityEngine.CoreModule.dll"),
    managedDir);

Console.WriteLine($"Prepared compile-time reference assemblies in {outDir}");
return 0;

static void PatchMscorlib(string srcPath, string dstPath)
{
    var resolver = new DefaultAssemblyResolver();
    resolver.AddSearchDirectory(Path.GetDirectoryName(srcPath)!);
    using var asm = AssemblyDefinition.ReadAssembly(srcPath, new ReaderParameters { AssemblyResolver = resolver });
    var mod = asm.MainModule;

    // 1. Ensure System.Runtime.InteropServices.CharSet enum exists with standard fields
    var charSet = mod.GetType("System.Runtime.InteropServices.CharSet");
    if (charSet == null)
    {
        charSet = new TypeDefinition(
            "System.Runtime.InteropServices",
            "CharSet",
            TypeAttributes.Public | TypeAttributes.Sealed,
            mod.GetType("System.Enum"));
        mod.Types.Add(charSet);
    }
    if (!charSet.Fields.Any(f => f.Name == "value__"))
    {
        charSet.Fields.Add(new FieldDefinition("value__",
            FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName,
            mod.TypeSystem.Int32));
    }
    EnsureEnumValue(charSet, "None", 1);
    EnsureEnumValue(charSet, "Ansi", 2);
    EnsureEnumValue(charSet, "Unicode", 3);
    EnsureEnumValue(charSet, "Auto", 4);

    // 2. Ensure LayoutKind has Auto/Sequential/Explicit
    var layoutKind = mod.GetType("System.Runtime.InteropServices.LayoutKind");
    if (layoutKind != null)
    {
        EnsureEnumValue(layoutKind, "Sequential", 0);
        EnsureEnumValue(layoutKind, "Explicit", 2);
        EnsureEnumValue(layoutKind, "Auto", 3);
    }

    // 3. Ensure StructLayoutAttribute has .ctor(LayoutKind), .ctor(short), Pack, Size, CharSet
    var sla = mod.GetType("System.Runtime.InteropServices.StructLayoutAttribute");
    if (sla != null && layoutKind != null)
    {
        if (!sla.Methods.Any(m => m.IsConstructor && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == layoutKind.FullName))
        {
            var ctor = new MethodDefinition(".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                mod.TypeSystem.Void);
            ctor.Parameters.Add(new ParameterDefinition("layoutKind", ParameterAttributes.None, layoutKind));
            ctor.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
            sla.Methods.Add(ctor);
        }
        if (!sla.Methods.Any(m => m.IsConstructor && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Int16))
        {
            var ctor = new MethodDefinition(".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                mod.TypeSystem.Void);
            ctor.Parameters.Add(new ParameterDefinition("layoutKind", ParameterAttributes.None, mod.TypeSystem.Int16));
            ctor.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
            sla.Methods.Add(ctor);
        }
        EnsureField(sla, "Pack", mod.TypeSystem.Int32);
        EnsureField(sla, "Size", mod.TypeSystem.Int32);
        EnsureField(sla, "CharSet", charSet);
    }

    // 4. Ensure DllImportAttribute has CharSet field if stripped
    var dllImport = mod.GetType("System.Runtime.InteropServices.DllImportAttribute");
    if (dllImport != null)
    {
        EnsureField(dllImport, "CharSet", charSet);
    }

    // 5. Restore INotifyCompletion if stripped (awaiters implement ICriticalNotifyCompletion : INotifyCompletion)
    var iNotify = mod.GetType("System.Runtime.CompilerServices.INotifyCompletion");
    if (iNotify == null)
    {
        iNotify = new TypeDefinition(
            "System.Runtime.CompilerServices",
            "INotifyCompletion",
            TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
        var onCompleted = new MethodDefinition("OnCompleted",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            mod.TypeSystem.Void);
        onCompleted.Parameters.Add(new ParameterDefinition("continuation", ParameterAttributes.None, mod.GetType("System.Action")));
        iNotify.Methods.Add(onCompleted);
        mod.Types.Add(iNotify);
    }
    var iCrit = mod.GetType("System.Runtime.CompilerServices.ICriticalNotifyCompletion");
    if (iCrit != null && !iCrit.Interfaces.Any(i => i.InterfaceType.FullName == iNotify.FullName))
    {
        iCrit.Interfaces.Add(new InterfaceImplementation(iNotify));
    }
    foreach (var tName in new[]
    {
        "System.Runtime.CompilerServices.TaskAwaiter",
        "System.Runtime.CompilerServices.TaskAwaiter`1",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable/ConfiguredTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1/ConfiguredTaskAwaiter",
        "System.Runtime.CompilerServices.YieldAwaitable/YieldAwaiter"
    })
    {
        var t = mod.GetType(tName);
        if (t != null && !t.Interfaces.Any(i => i.InterfaceType.FullName == iNotify.FullName))
            t.Interfaces.Add(new InterfaceImplementation(iNotify));
    }

    // 5b. Restore stripped AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter, ref TStateMachine)
    //     Roslyn requires its signature even when emitting AwaitUnsafeOnCompleted for ICriticalNotifyCompletion awaiters.
    var iAsyncStateMachine = mod.GetType("System.Runtime.CompilerServices.IAsyncStateMachine");
    if (iAsyncStateMachine != null)
    {
        foreach (var bName in new[]
        {
            "System.Runtime.CompilerServices.AsyncVoidMethodBuilder",
            "System.Runtime.CompilerServices.AsyncTaskMethodBuilder",
            "System.Runtime.CompilerServices.AsyncTaskMethodBuilder`1"
        })
        {
            var bt = mod.GetType(bName);
            if (bt != null && !bt.Methods.Any(m => m.Name == "AwaitOnCompleted"))
            {
                var m = new MethodDefinition("AwaitOnCompleted",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                var tAwaiter = new GenericParameter("TAwaiter", m);
                tAwaiter.Constraints.Add(new GenericParameterConstraint(iNotify));
                var tSm = new GenericParameter("TStateMachine", m);
                tSm.Constraints.Add(new GenericParameterConstraint(iAsyncStateMachine));
                m.GenericParameters.Add(tAwaiter);
                m.GenericParameters.Add(tSm);
                m.Parameters.Add(new ParameterDefinition("awaiter", ParameterAttributes.None, new ByReferenceType(tAwaiter)));
                m.Parameters.Add(new ParameterDefinition("stateMachine", ParameterAttributes.None, new ByReferenceType(tSm)));
                m.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
                bt.Methods.Add(m);
            }
        }
    }

    // 6. Restore stripped compile-time primitive constants (inlined by csc; never referenced at runtime)
    RestoreConst(mod.GetType("System.Single"), "MinValue", mod.TypeSystem.Single, float.MinValue);
    RestoreConst(mod.GetType("System.Single"), "MaxValue", mod.TypeSystem.Single, float.MaxValue);
    RestoreConst(mod.GetType("System.Single"), "Epsilon", mod.TypeSystem.Single, float.Epsilon);
    RestoreConst(mod.GetType("System.Single"), "NegativeInfinity", mod.TypeSystem.Single, float.NegativeInfinity);
    RestoreConst(mod.GetType("System.Single"), "PositiveInfinity", mod.TypeSystem.Single, float.PositiveInfinity);
    RestoreConst(mod.GetType("System.Single"), "NaN", mod.TypeSystem.Single, float.NaN);

    RestoreConst(mod.GetType("System.Double"), "MinValue", mod.TypeSystem.Double, double.MinValue);
    RestoreConst(mod.GetType("System.Double"), "MaxValue", mod.TypeSystem.Double, double.MaxValue);
    RestoreConst(mod.GetType("System.Double"), "NegativeInfinity", mod.TypeSystem.Double, double.NegativeInfinity);
    RestoreConst(mod.GetType("System.Double"), "PositiveInfinity", mod.TypeSystem.Double, double.PositiveInfinity);
    RestoreConst(mod.GetType("System.Double"), "NaN", mod.TypeSystem.Double, double.NaN);

    RestoreConst(mod.GetType("System.Int32"), "MinValue", mod.TypeSystem.Int32, int.MinValue);
    RestoreConst(mod.GetType("System.Int32"), "MaxValue", mod.TypeSystem.Int32, int.MaxValue);
    RestoreConst(mod.GetType("System.UInt32"), "MinValue", mod.TypeSystem.UInt32, uint.MinValue);
    RestoreConst(mod.GetType("System.UInt32"), "MaxValue", mod.TypeSystem.UInt32, uint.MaxValue);
    RestoreConst(mod.GetType("System.UInt16"), "MinValue", mod.TypeSystem.UInt16, ushort.MinValue);
    RestoreConst(mod.GetType("System.UInt16"), "MaxValue", mod.TypeSystem.UInt16, ushort.MaxValue);
    RestoreConst(mod.GetType("System.Int16"), "MinValue", mod.TypeSystem.Int16, short.MinValue);
    RestoreConst(mod.GetType("System.Int16"), "MaxValue", mod.TypeSystem.Int16, short.MaxValue);
    RestoreConst(mod.GetType("System.Int64"), "MinValue", mod.TypeSystem.Int64, long.MinValue);
    RestoreConst(mod.GetType("System.Int64"), "MaxValue", mod.TypeSystem.Int64, long.MaxValue);
    RestoreConst(mod.GetType("System.Byte"), "MinValue", mod.TypeSystem.Byte, byte.MinValue);
    RestoreConst(mod.GetType("System.Byte"), "MaxValue", mod.TypeSystem.Byte, byte.MaxValue);

    asm.Write(dstPath);
}

static void PatchUnityCore(string srcPath, string dstPath, string managedDir)
{
    var resolver = new DefaultAssemblyResolver();
    resolver.AddSearchDirectory(managedDir);
    using var asm = AssemblyDefinition.ReadAssembly(srcPath, new ReaderParameters { AssemblyResolver = resolver });
    var mod = asm.MainModule;

    var mathf = mod.GetType("UnityEngine.Mathf");
    if (mathf != null)
    {
        RestoreConst(mathf, "PI", mod.TypeSystem.Single, 3.14159274f);
        RestoreConst(mathf, "Deg2Rad", mod.TypeSystem.Single, 0.0174532924f);
        RestoreConst(mathf, "Rad2Deg", mod.TypeSystem.Single, 57.29578f);
        RestoreConst(mathf, "Infinity", mod.TypeSystem.Single, float.PositiveInfinity);
        RestoreConst(mathf, "NegativeInfinity", mod.TypeSystem.Single, float.NegativeInfinity);
    }

    var app = mod.GetType("UnityEngine.Application");
    if (app != null && !app.Events.Any(e => e.Name == "quitting"))
    {
        var actionRef = mod.ImportReference(new TypeReference("System", "Action", mod, mod.TypeSystem.CoreLibrary));
        var addMethod = new MethodDefinition("add_quitting",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        addMethod.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, actionRef));
        addMethod.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
        app.Methods.Add(addMethod);

        var remMethod = new MethodDefinition("remove_quitting",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        remMethod.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, actionRef));
        remMethod.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
        app.Methods.Add(remMethod);

        app.Events.Add(new EventDefinition("quitting", EventAttributes.None, actionRef)
        {
            AddMethod = addMethod,
            RemoveMethod = remMethod
        });
    }

    asm.Write(dstPath);
}

static void EnsureEnumValue(TypeDefinition enumType, string name, int value)
{
    if (enumType.Fields.Any(f => f.Name == name)) return;
    enumType.Fields.Add(new FieldDefinition(name,
        FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
        enumType) { Constant = value });
}

static void EnsureField(TypeDefinition type, string name, TypeReference fieldType)
{
    if (type.Fields.Any(f => f.Name == name)) return;
    type.Fields.Add(new FieldDefinition(name, FieldAttributes.Public, fieldType));
}

static void RestoreConst(TypeDefinition? type, string name, TypeReference fieldType, object value)
{
    if (type == null || type.Fields.Any(f => f.Name == name)) return;
    type.Fields.Add(new FieldDefinition(name,
        FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
        fieldType) { Constant = value });
}

static int CheckCompat(string stockPath, string builtPath)
{
    var r1 = new DefaultAssemblyResolver();
    r1.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(stockPath))!);
    var r2 = new DefaultAssemblyResolver();
    r2.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(stockPath))!);
    using var a1 = AssemblyDefinition.ReadAssembly(stockPath, new ReaderParameters { AssemblyResolver = r1 });
    using var a2 = AssemblyDefinition.ReadAssembly(builtPath, new ReaderParameters { AssemblyResolver = r2 });

    static IEnumerable<TypeDefinition> GetAllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var t in types)
        {
            yield return t;
            if (t.HasNestedTypes)
                foreach (var n in GetAllTypes(t.NestedTypes))
                    yield return n;
        }
    }

    var t1 = GetAllTypes(a1.MainModule.Types).ToDictionary(t => t.FullName);
    var t2 = GetAllTypes(a2.MainModule.Types).ToDictionary(t => t.FullName);

    static bool IsUnitySerialized(FieldDefinition f)
    {
        if (f.IsStatic || f.IsLiteral || f.IsInitOnly || f.IsNotSerialized) return false;
        if (f.CustomAttributes.Any(a => a.AttributeType.Name == "NonSerializedAttribute")) return false;
        if (f.IsPublic) return true;
        return f.CustomAttributes.Any(a => a.AttributeType.Name == "SerializeField" || a.AttributeType.Name == "SerializeReference");
    }

    int diffs = 0;
    foreach (var kv in t1)
    {
        if (kv.Key.StartsWith("<") || kv.Key.Contains("/<")) continue;
        if (!t2.TryGetValue(kv.Key, out var bt))
        {
            Console.WriteLine($"MISSING TYPE: {kv.Key}");
            diffs++;
            continue;
        }
        var f1 = kv.Value.Fields.Where(IsUnitySerialized).Select(f => $"{f.FieldType.FullName} {f.Name}").ToList();
        var f2 = bt.Fields.Where(IsUnitySerialized).Select(f => $"{f.FieldType.FullName} {f.Name}").ToList();
        if (!f1.SequenceEqual(f2))
        {
            Console.WriteLine($"FIELD DIFF in {kv.Key}:");
            foreach (var x in f1.Except(f2)) Console.WriteLine($"  - stock only: {x}");
            foreach (var x in f2.Except(f1)) Console.WriteLine($"  + built only: {x}");
            if (f1.Count == f2.Count && !f1.Except(f2).Any())
                Console.WriteLine("  (order changed!)");
            diffs++;
        }
        // Also check base type match
        if (kv.Value.BaseType?.FullName != bt.BaseType?.FullName)
        {
            Console.WriteLine($"BASE DIFF in {kv.Key}: stock={kv.Value.BaseType?.FullName} built={bt.BaseType?.FullName}");
            diffs++;
        }
    }
    Console.WriteLine($"Total diffs: {diffs}");
    return diffs > 0 ? 2 : 0;
}
