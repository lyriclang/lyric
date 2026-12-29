using Lyric.Core;

namespace Lyric.AST;

/// <summary>A value written where a type argument stands, <c>Vec&lt;float32, 8&gt;</c>: the
/// argument of a value parameter, <c>const N: int</c>. A constant's name stands there as a
/// <see cref="NamedType"/>, which says which it is only once it is resolved.</summary>
public sealed record ValueTypeNode(Expr Value, Span Span) : TypeNode(Span);

/// <summary><c>zeros&lt;N = 8&gt;()</c>: an argument that names its parameter, written in an expression.
/// A written type keeps the names beside its arguments (<see cref="NamedType.ArgumentNames"/>).</summary>
public sealed record NamedArgumentNode(string Name, TypeNode Value, Span Span) : TypeNode(Span);
