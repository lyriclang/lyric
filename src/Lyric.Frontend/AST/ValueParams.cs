using Lyric.Core;

namespace Lyric.AST;

/// <summary>A value written where a type argument stands, <c>Vec&lt;float32, 8&gt;</c>: the
/// argument of a value parameter, <c>const N: int</c>. A constant's name stands there as a
/// <see cref="NamedType"/>, which says which it is only once it is resolved.</summary>
public sealed record ValueTypeNode(Expr Value, Span Span) : TypeNode(Span);
