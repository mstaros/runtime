// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

public static class DynamicMethodRidExhaustion
{
    // A MethodDesc keeps only the low 12 bits of its token, so a token cannot tell more than 4096 methods apart.
    [Fact]
    public static void MoreRuntimeAsyncDynamicMethodsThanDistinctTokensRunTheirOwnBodies()
    {
        var methods = new Func<Task<int>>[4200];
        for (int i = 0; i < methods.Length; i++)
        {
            methods[i] = CreateRuntimeAsyncDynamicMethod("RuntimeAsyncMethod" + i, i);
        }

        foreach (int i in Enumerable.Range(0, 200).Concat(Enumerable.Range(4000, 200)))
        {
            Assert.Equal(i, methods[i]().GetAwaiter().GetResult());
        }
    }

    private static Func<Task<int>> CreateRuntimeAsyncDynamicMethod(string name, int value)
    {
        DynamicMethod dynamicMethod = new DynamicMethod(
            name,
            typeof(Task<int>),
            Type.EmptyTypes,
            typeof(DynamicMethodRidExhaustion));
        dynamicMethod.SetImplementationFlags(MethodImplAttributes.Async);

        ILGenerator ilGenerator = dynamicMethod.GetILGenerator();
        ilGenerator.Emit(OpCodes.Ldc_I4, value);
        ilGenerator.Emit(OpCodes.Ret);
        return dynamicMethod.CreateDelegate<Func<Task<int>>>();
    }
}
