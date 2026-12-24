// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

.assembly extern System.Runtime
{
}

.assembly ComparisonTests
{
}

.class public auto ansi beforefieldinit ComparisonTestsType
       extends [System.Runtime]System.Object
{
    .method static public hidebysig void Comparison.NullWithObjRef_Valid() cil managed
    {
        .locals init (
            class [System.Runtime]System.Object V_0
        )
        ldnull
        ldloc.0
        cgt.un
        pop
        ret
    }

    .method static public hidebysig void Comparison.ObjRefWithNull_Valid() cil managed
    {
        .locals init (
            class [System.Runtime]System.Object V_0
        )
        ldloc.0
        ldnull
        cgt.un
        pop
        ret
    }

    .method static public hidebysig void Comparison.SameObjRefType_Valid(string a, string b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ldarg.0
        ldarg.1
        beq.s     lbl_ret
    lbl_ret:
        ret
    }

    .method static public hidebysig void Comparison.OrderSameObjRefType_Invalid_StackUnexpected(string a, string b) cil managed
    {
        ldarg.0
        ldarg.1
        clt
        pop
        ret
    }

    .method static public hidebysig void Comparison.SameEnumType_Valid(valuetype [System.Runtime]System.DayOfWeek a, valuetype [System.Runtime]System.DayOfWeek b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.SameNativeInt_Valid(native int a, native int b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.SameInt32_Valid(int32 a, int32 b) cil managed
    {
        ldarg.0
        ldarg.1
        clt
        pop
        ret
    }

    .method static public hidebysig void Comparison.SameInt64_Valid(int64 a, int64 b) cil managed
    {
        ldarg.0
        ldarg.1
        clt
        pop
        ret
    }

    .method static public hidebysig void Comparison.Int32WithNativeInt_Valid(int32 a, native int b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.NativeIntWithInt32_Valid(native int a, int32 b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.Int32WithInt64_Invalid_StackUnexpected(int32 a, int64 b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.Int64WithInt32_Invalid_StackUnexpected(int64 a, int32 b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.BranchOnInt64WithInt32_Invalid_StackUnexpected(int64 a, int32 b) cil managed
    {
        ldarg.0
        ldarg.1
        blt.s     lbl_ret
    lbl_ret:
        ret
    }

    .method static public hidebysig void Comparison.SameValueType_Invalid_StackUnexpected(valuetype [System.Runtime]System.Decimal a, valuetype [System.Runtime]System.Decimal b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.SameNullable_Invalid_StackUnexpected(valuetype [System.Runtime]System.Nullable`1<int32> a, valuetype [System.Runtime]System.Nullable`1<int32> b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }

    .method static public hidebysig void Comparison.BranchOnSameValueType_Invalid_StackUnexpected(valuetype [System.Runtime]System.Decimal a, valuetype [System.Runtime]System.Decimal b) cil managed
    {
        ldarg.0
        ldarg.1
        beq.s     lbl_ret
    lbl_ret:
        ret
    }

    .method static public hidebysig void Comparison.SameGenericParameter_Invalid_StackUnexpected<T>(!!T a, !!T b) cil managed
    {
        ldarg.0
        ldarg.1
        ceq
        pop
        ret
    }
}
