using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;

namespace Lyric.Parsing;

/// <summary>
/// The pattern parser plus <c>match</c> and <c>if</c> as expressions. Or-patterns
/// (<c>a | b</c>) are the outermost level; ranges (<c>0..=9</c>) and variants
/// sit below them. Pattern literals reuse <see cref="ParsePrimary"/>.
/// </summary>
public sealed partial class Parser
{
    /// <summary>Entry point for a single pattern, used by tests.</summary>
    public Pattern ParsePattern()
    {
        var pattern = ParseOrPattern();
        if (!_buffer.AtEnd)
            _de.Report("LYR-PAR0001", Severity.Error, _buffer.Current.Span,
                $"unexpected token after pattern: {Shown(_buffer.Current)}");
        return pattern;
    }

    private Pattern ParseOrPattern()
    {
        var first = ParsePatternPrimary();
        if (!_buffer.Check(TokenKind.Pipe)) return first;
        var alts = new List<Pattern> { first };
        while (_buffer.Match(TokenKind.Pipe))
            alts.Add(ParsePatternPrimary());
        return new OrPattern(alts.ToArray(), Span.Union(first.Span, alts[^1].Span));
    }

    private Pattern ParsePatternPrimary()
    {
        NeedStack();
        var cur = _buffer.Current;
        switch (cur.TokenKind)
        {
            case TokenKind.IntLiteral:
            case TokenKind.FloatLiteral:
            case TokenKind.StringLiteral:
            case TokenKind.CharLiteral:
            case TokenKind.True:
            case TokenKind.False:
            case TokenKind.Null:
            case TokenKind.Minus: // negatives numerisches Literal
            {
                var low = ParsePatternLiteral();
                if (_buffer.Check(TokenKind.DotDot) || _buffer.Check(TokenKind.DotDotEqual))
                {
                    var inclusive = _buffer.Current.TokenKind == TokenKind.DotDotEqual;
                    _buffer.Advance();
                    var high = ParsePatternLiteral();
                    return new RangePattern(low, high, inclusive, Span.Union(low.Span, high.Span));
                }
                return new LiteralPattern(low, low.Span);
            }
            case TokenKind.Identifier:
                if (AtContextual("_"))
                {
                    _buffer.Advance();
                    // '_: Circle': the type is tested, nothing is bound.
                    if (_buffer.Match(TokenKind.Colon))
                    {
                        var tested = ParseType();
                        return new TypePattern(null, tested, Span.Union(cur.Span, tested.Span)) { NameSpan = cur.Span };
                    }
                    if (_buffer.Check(TokenKind.In)) return FinishTypeSet(null, cur);
                    return new WildcardPattern(cur.Span);
                }
                return ParsePathPattern();
            // '.Red', '.Num(v)', '.Rect { w = 0, h }': the variant of the scrutinee's enum, the
            // enum unnamed.
            case TokenKind.Dot when _buffer.Peek(1).TokenKind == TokenKind.Identifier:
            {
                _buffer.Advance();
                var name = _buffer.Advance();
                return FinishVariantPattern([_sm.Slice(name.Span).ToString()], [name.Span], cur, name, implicitMember: true);
            }
            case TokenKind.LParen:
                return ParseTuplePattern();
            case TokenKind.LBracket:
                return ParseArrayPattern();
            default:
                _de.Report("LYR-PAR0033", Severity.Error, cur.Span, $"expected a pattern, got {Shown(cur)}");
                if (cur.TokenKind is not (TokenKind.Eof or TokenKind.RParen or TokenKind.RBrace
                    or TokenKind.RBracket or TokenKind.Comma or TokenKind.FatArrow or TokenKind.Pipe))
                    _buffer.Advance();
                return new ErrorPattern(cur.Span);
        }
    }

    // A literal expression as a pattern value, optionally with a leading '-'.
    private Expr ParsePatternLiteral()
    {
        if (_buffer.Check(TokenKind.Minus))
        {
            var minus = _buffer.Advance();

            // Only a NUMBER may be negated here. ParsePrimary would happily read '-y' — an
            // identifier — and the lowering would evaluate it: a pattern that quietly matches a
            // runtime value, which grammar §7 does not have.
            if (_buffer.Current.TokenKind is not (TokenKind.IntLiteral or TokenKind.FloatLiteral))
            {
                _de.Report("LYR-PAR0033", Severity.Error, _buffer.Current.Span,
                    $"expected a numeric literal after '-' in a pattern, got {Shown(_buffer.Current)}");
                return new ErrorExpr(Span.Union(minus.Span, _buffer.Current.Span));
            }

            var atom = ParsePrimary();
            return new UnaryExpr(UnaryOp.Neg, atom, Span.Union(minus.Span, atom.Span));
        }

        // The same guard for the unsigned side: a range's high bound arrives here with the
        // token unchecked, so '3..y' would otherwise read an identifier as its limit.
        if (_buffer.Current.TokenKind is not (TokenKind.IntLiteral or TokenKind.FloatLiteral
            or TokenKind.StringLiteral or TokenKind.CharLiteral or TokenKind.True
            or TokenKind.False or TokenKind.Null))
        {
            _de.Report("LYR-PAR0033", Severity.Error, _buffer.Current.Span,
                $"expected a literal in a pattern, got {Shown(_buffer.Current)}");
            var span = _buffer.Current.Span;
            return new ErrorExpr(span);
        }

        return ParsePrimary();
    }

    private Pattern ParsePathPattern()
    {
        var first = _buffer.Advance(); // an identifier, not '_'
        var path = new List<string> { _sm.Slice(first.Span).ToString() };
        var pathSpans = new List<Span> { first.Span };
        var last = first;
        while (_buffer.Match(TokenKind.Dot) || MatchDoubleColon())
        {
            last = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                $"expected identifier in pattern path, got {Shown(_buffer.Current)}");
            path.Add(_sm.Slice(last.Span).ToString());
            pathSpans.Add(last.Span);
        }

        // A single bare identifier is a binding — always (a variant is written '.Red' or
        // 'Signal.Red'; a name that spells a variant is refused by the sema). A qualified one,
        // and a name with a payload, is a variant.
        if (path.Count == 1 && !_buffer.Check(TokenKind.LParen) && !_buffer.Check(TokenKind.LBrace))
        {
            // 'c: Circle': the type pattern, the form of 'catch (e: T)'.
            if (_buffer.Match(TokenKind.Colon))
            {
                var tested = ParseType();
                return new TypePattern(path[0], tested, Span.Union(first.Span, tested.Span)) { NameSpan = first.Span };
            }
            if (_buffer.Check(TokenKind.In)) return FinishTypeSet(path[0], first);
            return new BindingPattern(path[0], first.Span);
        }
        return FinishVariantPattern(path, [.. pathSpans], first, last, implicitMember: false);
    }

    /// <summary>
    /// <c>s in [Circle, Rect]</c>, after the name: one type bare, several in brackets — the
    /// list rule, as on <c>catch (e in [A, B])</c>. Unlike the clause, no bracket-less list
    /// is read as the set meant: a ',' after the type is the next element of the pattern around
    /// it, <c>(s in Circle, n)</c>.
    /// </summary>
    private Pattern FinishTypeSet(string? name, Token first)
    {
        _buffer.Advance(); // 'in'
        if (!_buffer.Check(TokenKind.LBracket))
        {
            var one = ParseType();
            return new TypeSetPattern(name, [one], Span.Union(first.Span, one.Span)) { NameSpan = first.Span };
        }
        var open = _buffer.Advance();
        var listed = new List<TypeNode>();
        while (!_buffer.Check(TokenKind.RBracket) && !_buffer.AtEnd)
        {
            listed.Add(ParseType());
            if (!_buffer.Match(TokenKind.Comma)) break;
        }
        var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close the pattern's types");
        if (listed.Count == 0)
            _de.Report("LYR-PAR0049", Severity.Error, Span.Union(open.Span, close.Span),
                "a type set names its types — '_' is the pattern that matches everything");
        return new TypeSetPattern(name, listed.ToArray(), Span.Union(first.Span, close.Span)) { NameSpan = first.Span };
    }

    /// <summary>The payload of a variant pattern after its name: <c>(…)</c>, <c>{ … }</c>, or none.</summary>
    private Pattern FinishVariantPattern(List<string> path, Span[] pathSpans, Token first, Token last, bool implicitMember)
    {
        if (_buffer.Check(TokenKind.LParen)) // tuple variant: Circle(r)
        {
            _buffer.Advance();
            var elems = new List<Pattern>();
            if (!_buffer.Check(TokenKind.RParen))
                do { elems.Add(ParseOrPattern()); } while (_buffer.Match(TokenKind.Comma) && !_buffer.Check(TokenKind.RParen));
            var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' in variant pattern");
            return new VariantPattern(path.ToArray(), elems.ToArray(), null, Span.Union(first.Span, close.Span)) { IsImplicit = implicitMember, PathSpans = pathSpans };
        }

        if (_buffer.Check(TokenKind.LBrace)) // struct variant: Triangle { a, b, c }
        {
            _buffer.Advance();
            var fields = new List<FieldPattern>();
            while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
            {
                fields.Add(ParseFieldPattern());
                if (!_buffer.Match(TokenKind.Comma)) break;
            }
            var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' in struct pattern");
            return new VariantPattern(path.ToArray(), null, fields.ToArray(), Span.Union(first.Span, close.Span)) { IsImplicit = implicitMember, PathSpans = pathSpans };
        }

        return new VariantPattern(path.ToArray(), null, null, Span.Union(first.Span, last.Span)) { IsImplicit = implicitMember, PathSpans = pathSpans };
    }

    private FieldPattern ParseFieldPattern()
    {
        var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
            $"expected field name in pattern, got {Shown(_buffer.Current)}");
        Pattern? sub = null;
        var end = nameTok.Span;
        // 'x: _' is read as the 'x = _' it stands for, said once where the ':' stands
        if (_buffer.Check(TokenKind.Colon))
        {
            ExpectInitializerEqual(nameTok.Span, "expected '=' in struct pattern (':' is only for types)");
            sub = ParseOrPattern();
            end = sub.Span;
        }
        else if (_buffer.Match(TokenKind.Equal)) // x = Pattern
        {
            sub = ParseOrPattern();
            end = sub.Span;
        }
        return new FieldPattern(_sm.Slice(nameTok.Span).ToString(), sub, Span.Union(nameTok.Span, end)) { NameSpan = nameTok.Span };
    }

    /// <summary>
    /// <c>[]</c>, <c>[a, b]</c>, <c>[first, ..]</c>, <c>[.., last]</c>, <c>[a, ..rest, z]</c>.
    ///
    /// <para>At most ONE rest: two would leave the positions between them unplaceable. The
    /// check is here rather than in the sema because it is a question about the written form.</para>
    /// </summary>
    private Pattern ParseArrayPattern()
    {
        var open = _buffer.Advance(); // '['
        var elements = new List<Pattern>();
        var rests = 0;
        while (!_buffer.Check(TokenKind.RBracket) && !_buffer.AtEnd)
        {
            if (_buffer.Check(TokenKind.DotDot))
            {
                var dots = _buffer.Advance();
                string? name = null;
                var end = dots.Span;
                var nameSpan = new Span(dots.Span.File, dots.Span.End, dots.Span.End); // no name
                if (_buffer.Check(TokenKind.Identifier) && !AtContextual("_"))
                {
                    var nameTok = _buffer.Advance();
                    name = _sm.Slice(nameTok.Span).ToString();
                    end = nameTok.Span;
                    nameSpan = nameTok.Span;
                }
                else if (AtContextual("_"))
                {
                    end = _buffer.Advance().Span; // '.._' is the anonymous rest spelled out
                }
                if (++rests == 2)
                    _de.Report("LYR-PAR0033", Severity.Error, dots.Span,
                        "an array pattern takes at most one '..' — with two, the positions between them could not be placed");
                elements.Add(new RestPattern(name, Span.Union(dots.Span, end)) { NameSpan = nameSpan });
            }
            else
            {
                elements.Add(ParseOrPattern());
            }
            if (!_buffer.Match(TokenKind.Comma)) break;
        }
        var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close array pattern");
        return new ArrayPattern(elements.ToArray(), Span.Union(open.Span, close.Span));
    }

    private Pattern ParseTuplePattern()
    {
        var open = _buffer.Advance(); // '('
        var first = ParseOrPattern();
        if (_buffer.Check(TokenKind.Comma))
        {
            var elems = new List<Pattern> { first };
            while (_buffer.Match(TokenKind.Comma))
            {
                if (_buffer.Check(TokenKind.RParen)) break;
                elems.Add(ParseOrPattern());
            }
            var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close tuple pattern");
            return new TuplePattern(elems.ToArray(), Span.Union(open.Span, close.Span));
        }
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close pattern group");
        return first; // grouping
    }

    // --- match (§5/§6.2) ---

    private MatchExpr ParseMatchExpr()
    {
        var kw = _buffer.Advance(); // 'match'
        var (scrutinee, arms, end) = ParseMatchCore();
        return new MatchExpr(scrutinee, arms, Span.Union(kw.Span, end));
    }

    // Parses '(' Expr ')' '{' { MatchArm } '}'; the caller has consumed the 'match'.
    private (Expr Scrutinee, MatchArm[] Arms, Span End) ParseMatchCore()
    {
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'match'");
        var scrutinee = ParseExpr(0);
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after match scrutinee");
        _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open match body");

        var arms = new List<MatchArm>();
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            var before = _buffer.Position;
            var arm = ParseMatchArm();
            arms.Add(arm);
            if (_buffer.Position == before) { _buffer.Advance(); continue; }
            if (_buffer.Check(TokenKind.RBrace)) break;
            // Block arm: the comma is optional. Expression arm: required, except on the last arm.
            if (arm.Body is Block) _buffer.Match(TokenKind.Comma);
            else _buffer.Expect(TokenKind.Comma, "LYR-PAR0035", "expected ',' after match arm");
        }

        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close match body");
        return (scrutinee, arms.ToArray(), close.Span);
    }

    private MatchArm ParseMatchArm()
    {
        var pattern = ParseOrPattern();

        // A guard is followed by '=>', so a parenthesized guard '(x > 0) => …' looks exactly
        // like a lambda to the lookahead. The first '(' of a guard opens a group, never a
        // lambda; a lambda inside the guard ('xs.any((y) => y > 0)') is deeper and unaffected.
        Expr? guard = null;
        if (_buffer.Match(TokenKind.If))
        {
            _guardHead = true;
            _inGuard = true;
            guard = ParseExpr(0);
            _guardHead = false;
            _inGuard = false;
        }
        _buffer.Expect(TokenKind.FatArrow, "LYR-PAR0034", $"expected '=>' in match arm, got {Shown(_buffer.Current)}");
        // A block arm is a value block: in a match expression its tail is the arm's value.
        Node body = _buffer.Check(TokenKind.LBrace) ? ParseBlock(valueBlock: true) : ParseExpr(0);
        return new MatchArm(pattern, guard, body, Span.Union(pattern.Span, End(body)));
    }

    // --- if as an expression: always needs an else ---

    private IfExpr ParseIfExpr()
    {
        var kw = _buffer.Advance(); // 'if'
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'if'");
        var savedStructInit = _allowStructInit;
        _allowStructInit = true;
        var cond = ParseCondition();
        _allowStructInit = savedStructInit;
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after if-condition");
        var then = ParseBranch();
        _buffer.Expect(TokenKind.Else, "LYR-PAR0036", "if-expression requires an 'else' branch");
        var elseBranch = ParseBranch(); // 'else if' falls out as a nested IfExpr; if is primary
        return new IfExpr(cond, then, elseBranch, Span.Union(kw.Span, Whole(elseBranch)));
    }

    /// <summary>A branch of an 'if' expression: an expression, 'if (c) a else b', or a
    /// value block, 'if (c) { …; a } else { …; b }'.</summary>
    private Expr ParseBranch() => _buffer.Check(TokenKind.LBrace) ? ParseValueBlock() : ParseExpr(0);

    /// <summary>A value block as an expression: the statements, and a tail without ';'
    /// that is the block's value.</summary>
    private BlockExpr ParseValueBlock()
    {
        var block = ParseBlock(valueBlock: true);
        return new BlockExpr(block, block.Span);
    }
}
