using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>One named parameter of an emitted delegate.</summary>
internal sealed record EmittedInput(string Name, Type Type, bool IsOptional, object? DefaultValue, string? Description = null);

/// <summary>
/// Emits a delegate with real, named parameters (so the catalog reads them by reflection) that forwards its arguments
/// as an object array, plus the ambient invocation context and cancellation token, to a handler.
/// </summary>
internal static class EmittedEndpointDelegate
{
    public static Delegate Create(
        IReadOnlyList<EmittedInput> inputs,
        Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>> handler)
    {
        var parameterTypes = inputs
            .Select(static input => input.Type)
            .Append(typeof(OperationInvocationContext))
            .Append(typeof(CancellationToken))
            .ToArray();
        var returnType = typeof(Task<AspNetCoreEndpointResponse>);
        var delegateType = Expression.GetDelegateType([.. parameterTypes, returnType]);
        var handlerType = typeof(Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>>);

        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"DotNetAgentSurface.AspNetCore.Invocation.{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("Invocation");
        var typeBuilder = module.DefineType(
            "EndpointInvocation",
            TypeAttributes.Public | TypeAttributes.Sealed);
        var wrapperDelegateField = typeBuilder.DefineField("_wrapperDelegate", handlerType, FieldAttributes.Private | FieldAttributes.InitOnly);
        var constructor = typeBuilder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [handlerType]);
        var constructorIl = constructor.GetILGenerator();
        constructorIl.Emit(OpCodes.Ldarg_0);
        constructorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        constructorIl.Emit(OpCodes.Ldarg_0);
        constructorIl.Emit(OpCodes.Ldarg_1);
        constructorIl.Emit(OpCodes.Stfld, wrapperDelegateField);
        constructorIl.Emit(OpCodes.Ret);

        var methodBuilder = typeBuilder.DefineMethod("InvokeAsync", MethodAttributes.Public, returnType, parameterTypes);
        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            var parameter = input.IsOptional
                ? methodBuilder.DefineParameter(index + 1, ParameterAttributes.Optional | ParameterAttributes.HasDefault, input.Name)
                : methodBuilder.DefineParameter(index + 1, ParameterAttributes.None, input.Name);
            if (input.IsOptional)
            {
                parameter.SetConstant(input.DefaultValue);
            }

            if (input.Description is not null)
            {
                parameter.SetCustomAttribute(new CustomAttributeBuilder(typeof(DescriptionAttribute).GetConstructor([typeof(string)])!, [input.Description]));
            }
        }

        methodBuilder.DefineParameter(parameterTypes.Length - 1, ParameterAttributes.Optional | ParameterAttributes.HasDefault, "invocationContext").SetConstant(null);
        methodBuilder.DefineParameter(parameterTypes.Length, ParameterAttributes.None, "cancellationToken");
        var il = methodBuilder.GetILGenerator();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, wrapperDelegateField);

        il.Emit(OpCodes.Ldc_I4, inputs.Count);
        il.Emit(OpCodes.Newarr, typeof(object));
        for (var index = 0; index < inputs.Count; index++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldarg, index + 1);
            if (inputs[index].Type.IsValueType)
            {
                il.Emit(OpCodes.Box, inputs[index].Type);
            }

            il.Emit(OpCodes.Stelem_Ref);
        }

        il.Emit(OpCodes.Ldarg, parameterTypes.Length - 1);
        il.Emit(OpCodes.Ldarg, parameterTypes.Length);
        il.Emit(OpCodes.Callvirt, handlerType.GetMethod("Invoke")!);
        il.Emit(OpCodes.Ret);

        var wrapperType = typeBuilder.CreateType()!;
        var wrapper = Activator.CreateInstance(wrapperType, handler)!;
        return Delegate.CreateDelegate(delegateType, wrapper, wrapperType.GetMethod("InvokeAsync")!);
    }
}
