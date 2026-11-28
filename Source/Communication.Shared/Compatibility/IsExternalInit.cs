namespace System.Runtime.CompilerServices;

/// <summary>
/// Compiler-required marker for <c>init</c> accessors and <c>record</c> types. netstandard2.1 does
/// not ship it (it arrived with .NET 5), so the compiler's code generation would fail without this
/// declaration. Internal — it adds nothing to the public surface and does not collide with the
/// .NET 5+ runtime type of the same name.
/// </summary>
internal static class IsExternalInit
{
}
