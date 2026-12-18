#if !NET11_0_OR_GREATER
// C# 15 unions need these runtime types, which only ship with .NET 11.
namespace System.Runtime.CompilerServices
{
    internal interface IUnion
    {
        object? Value { get; }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    internal sealed class UnionAttribute : Attribute { }
}
#endif
