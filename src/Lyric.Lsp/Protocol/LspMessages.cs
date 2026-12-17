using System.Text.Json.Serialization;

namespace Lyric.Lsp.Protocol;

// The subset of the protocol this server speaks. Every member the server neither reads nor writes
// is left out rather than carried as an unused field: an absent member is a question the server
// does not answer, and a present one that is always null is a promise it silently breaks.
//
// Names are mapped to camelCase by the serializer options; only members whose wire name is not the
// camelCase form of their C# name carry an explicit attribute.

/// <summary>A position in a document: both components 0-based, the character counted in UTF-16
/// code units.</summary>
/// <remarks>
/// The unit matters and is negotiated: the server announces <c>utf-16</c> in
/// <see cref="ServerCapabilities.PositionEncoding"/>, which is what <see cref="Core.Span"/> already
/// counts in. Announcing anything else would mean re-encoding every offset.
/// </remarks>
public sealed record Position
{
    public required int Line { get; init; }
    public required int Character { get; init; }
}

/// <summary>A half-open range, like <see cref="Core.Span"/>: <c>end</c> is the first position no
/// longer covered.</summary>
public sealed record Range
{
    public required Position Start { get; init; }
    public required Position End { get; init; }
}

/// <summary>The four levels an editor renders, one per compiler severity.</summary>
public enum LspSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4,
}

public sealed record LspDiagnostic
{
    public required Range Range { get; init; }
    public required LspSeverity Severity { get; init; }

    /// <summary>The stable identifier, <c>LYR-SEM0064</c> and its kind. A string rather than a
    /// number, because the diagnostic codes of this compiler are strings.</summary>
    public required string Code { get; init; }

    /// <summary>Where the code is explained: its page in the catalog.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodeDescription? CodeDescription { get; init; }

    /// <summary>Who is speaking. Editors show it beside the message when several servers report on
    /// one file.</summary>
    public string Source => "lyric";

    public required string Message { get; init; }

    /// <summary>The diagnostic's notes: other places that belong to the same finding. Editors
    /// list them under the message and jump on click.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LspDiagnosticRelatedInformation>? RelatedInformation { get; init; }

    /// <summary>How the editor draws it beyond the squiggle: unnecessary code fades, deprecated
    /// code is struck through.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LspDiagnosticTag>? Tags { get; init; }
}

/// <summary>The protocol's two presentation tags, by their wire numbers.</summary>
public enum LspDiagnosticTag
{
    Unnecessary = 1,
    Deprecated = 2,
}

/// <summary>One note of a diagnostic, as the protocol wants it: a place and what it has to do
/// with the finding.</summary>
public sealed record CodeDescription
{
    public required string Href { get; init; }
}

public sealed record LspDiagnosticRelatedInformation
{
    public required Location Location { get; init; }
    public required string Message { get; init; }
}

public sealed record PublishDiagnosticsParams
{
    public required string Uri { get; init; }

    /// <summary>The document version these diagnostics were computed from. A client uses it to
    /// discard an answer that its own newer edit has already invalidated — the second half of the
    /// guard <see cref="Analysis.AnalysisService"/> keeps on this side.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Version { get; init; }

    public required IReadOnlyList<LspDiagnostic> Diagnostics { get; init; }
}

public enum TextDocumentSyncKind
{
    None = 0,

    /// <summary>Every change carries the whole document. What this server asks for; see
    /// <see cref="Documents.DocumentStore"/>.</summary>
    Full = 1,

    Incremental = 2,
}

public sealed record TextDocumentSyncOptions
{
    /// <summary>Whether <c>didOpen</c> and <c>didClose</c> are sent at all. Required here: without
    /// <c>didClose</c> the diagnostics of a closed file would stay in the editor forever.</summary>
    public bool OpenClose => true;

    public required TextDocumentSyncKind Change { get; init; }
}

public sealed record ServerCapabilities
{
    public required TextDocumentSyncOptions TextDocumentSync { get; init; }
    public required string PositionEncoding { get; init; }

    /// <summary>Announced only because it is implemented. A capability a server declares and then
    /// answers with nothing is worse than one it never claimed: the editor shows an empty tooltip
    /// instead of leaving the gesture to another provider.</summary>
    public required bool HoverProvider { get; init; }

    public required bool DefinitionProvider { get; init; }

    public required bool DocumentSymbolProvider { get; init; }

    public required bool ReferencesProvider { get; init; }

    public required CompletionOptions CompletionProvider { get; init; }

    public required RenameOptions RenameProvider { get; init; }

    public required bool WorkspaceSymbolProvider { get; init; }

    public required SemanticTokensOptions SemanticTokensProvider { get; init; }

    public required SignatureHelpOptions SignatureHelpProvider { get; init; }

    public required bool FoldingRangeProvider { get; init; }

    public required bool InlayHintProvider { get; init; }

    public required bool DocumentFormattingProvider { get; init; }

    public required DiagnosticOptions DiagnosticProvider { get; init; }

    public required CodeActionOptions CodeActionProvider { get; init; }

    public required ExecuteCommandOptions ExecuteCommandProvider { get; init; }

    public required CodeLensOptions CodeLensProvider { get; init; }

    public bool TypeDefinitionProvider { get; init; }

    public bool ImplementationProvider { get; init; }

    public bool DocumentHighlightProvider { get; init; }

    public bool SelectionRangeProvider { get; init; }

    public bool CallHierarchyProvider { get; init; }

    public bool TypeHierarchyProvider { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DocumentLinkOptions? DocumentLinkProvider { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceServerCapabilities? Workspace { get; init; }
}

public sealed record DocumentLinkOptions
{
    public bool ResolveProvider => false;
}

public sealed record WorkspaceServerCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileOperationsServerCapabilities? FileOperations { get; init; }
}

public sealed record FileOperationsServerCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileOperationRegistrationOptions? WillRename { get; init; }
}

public sealed record FileOperationRegistrationOptions
{
    public required IReadOnlyList<FileOperationFilter> Filters { get; init; }
}

public sealed record FileOperationFilter
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scheme { get; init; }

    public required FileOperationPattern Pattern { get; init; }
}

public sealed record FileOperationPattern
{
    public required string Glob { get; init; }
}

/// <summary>Diagnostics a client asks for: a document's depend on other files (an import), and
/// workspace diagnostics cover the analysed project modules.</summary>
public sealed record DiagnosticOptions
{
    public required bool InterFileDependencies { get; init; }
    public required bool WorkspaceDiagnostics { get; init; }
}

public sealed record DocumentDiagnosticParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousResultId { get; init; }
}

/// <summary>The data of a <c>textDocument/diagnostic</c> the server gave up on: whether the client
/// should ask again.</summary>
public sealed record DiagnosticServerCancellationData
{
    public required bool RetriggerRequest { get; init; }
}

/// <summary>The full report of a document: the protocol's <c>RelatedFullDocumentDiagnosticReport</c>
/// without the related documents, which arrive pushed.</summary>
public sealed record FullDocumentDiagnosticReport
{
    public string Kind => "full";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultId { get; init; }

    public required IReadOnlyList<LspDiagnostic> Items { get; init; }
}

public sealed record UnchangedDocumentDiagnosticReport
{
    public string Kind => "unchanged";
    public required string ResultId { get; init; }
}

public sealed record WorkspaceDiagnosticParams
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Identifier { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PreviousResultId>? PreviousResultIds { get; init; }
}

public sealed record PreviousResultId
{
    public required string Uri { get; init; }
    public required string Value { get; init; }
}

public sealed record WorkspaceDiagnosticReport
{
    public required IReadOnlyList<WorkspaceDocumentDiagnosticReport> Items { get; init; }
}

public sealed record WorkspaceDocumentDiagnosticReport
{
    public required string Kind { get; init; }
    public required string Uri { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Version { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LspDiagnostic>? Items { get; init; }
}

public sealed record DocumentFormattingParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }

    /// <summary>Read for nothing: the formatter has one shape, and honoring a client's tab
    /// preference would make the editor a second place where a project's look is negotiated.
    /// Declared so the required member of the protocol deserializes rather than erroring.</summary>
    public FormattingOptions? Options { get; init; }
}

public sealed record FormattingOptions
{
    public int TabSize { get; init; }
    public bool InsertSpaces { get; init; }
}

/// <summary>What makes the editor ask for a signature without being told to.</summary>
public sealed record SignatureHelpOptions
{
    /// <summary>Opening a call and moving to the next argument — the two moments the question
    /// changes its answer.</summary>
    public required IReadOnlyList<string> TriggerCharacters { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RetriggerCharacters { get; init; }
}

public sealed record SignatureHelp
{
    public required IReadOnlyList<SignatureInformation> Signatures { get; init; }

    /// <summary>Always 0: Lyric has no overloading, so there is exactly one signature to show —
    /// the constraint mechanism is this language's overloading, and it does not fork
    /// signatures.</summary>
    public required int ActiveSignature { get; init; }

    public required int ActiveParameter { get; init; }
}

public sealed record SignatureInformation
{
    public required string Label { get; init; }

    /// <summary>Each a substring of <see cref="Label"/> by construction, which is what the
    /// client's highlight matches on. Empty when the callee is a function VALUE: the type knows
    /// no parameter names, and invented ones would read as fact.</summary>
    public required IReadOnlyList<ParameterInformation> Parameters { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarkupContent? Documentation { get; init; }
}

public sealed record ParameterInformation
{
    public required string Label { get; init; }
}

public sealed record FoldingRangeParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

/// <summary>Line-only folding. Character precision exists in the protocol and buys nothing here:
/// the foldable forms all end their line.</summary>
public sealed record FoldingRange
{
    public required int StartLine { get; init; }
    public required int EndLine { get; init; }
}

public sealed record InlayHintParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Range Range { get; init; }
}

public enum InlayHintKind
{
    Type = 1,
    Parameter = 2,
}

public sealed record InlayHint
{
    public required Position Position { get; init; }
    public required string Label { get; init; }
    public required InlayHintKind Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TextEdit>? TextEdits { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PaddingRight { get; init; }
}

/// <summary>Full document plus range tokens; delta requests are served against the last full answer.</summary>
public sealed record SemanticTokensOptions
{
    public required SemanticTokensLegend Legend { get; init; }
    public required SemanticTokensFullOptions Full { get; init; }
    public bool Range { get; init; }
}

/// <summary>The client may ask <c>textDocument/semanticTokens/full/delta</c>.</summary>
public sealed record SemanticTokensFullOptions
{
    public bool Delta { get; init; }
}

public sealed record SemanticTokensDeltaParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required string PreviousResultId { get; init; }
}

public sealed record SemanticTokensRangeParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Range Range { get; init; }
}

public sealed record SemanticTokensEdit
{
    public required int Start { get; init; }
    public required int DeleteCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? Data { get; init; }
}

public sealed record SemanticTokensDelta
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultId { get; init; }

    public required IReadOnlyList<SemanticTokensEdit> Edits { get; init; }
}

/// <summary>The names behind the indices in <see cref="SemanticTokens.Data"/>. Announced once;
/// order is meaning.</summary>
public sealed record SemanticTokensLegend
{
    public required IReadOnlyList<string> TokenTypes { get; init; }
    public required IReadOnlyList<string> TokenModifiers { get; init; }
}

public sealed record SemanticTokensParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

/// <summary>The flat quintuple stream: line delta, character delta, length, type index, modifier
/// bits — the protocol's own encoding, produced ready to send.</summary>
public sealed record SemanticTokens
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultId { get; init; }

    public required IReadOnlyList<int> Data { get; init; }
}

/// <summary>Announcing <c>prepareProvider</c> makes the editor ask before opening its rename box,
/// so a refusal arrives before the user types a new name — the better of the two moments.</summary>
public sealed record RenameOptions
{
    public required bool PrepareProvider { get; init; }
}

public sealed record RenameParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }
    public required string NewName { get; init; }
}

/// <summary>The answer to <c>prepareRename</c>: what to select and what to prefill.</summary>
public sealed record PrepareRenameResult
{
    public required Range Range { get; init; }
    public required string Placeholder { get; init; }
}

public sealed record TextEdit
{
    public required Range Range { get; init; }
    public required string NewText { get; init; }
}

/// <summary>
/// Edits over possibly many files, in one of two shapes: <c>changes</c>, keyed by URI, which every
/// client accepts, or <c>documentChanges</c>, which carries the version of each open document the
/// edits were computed for and so lets the client refuse edits that no longer fit. A client that
/// announces <c>workspace.workspaceEdit.documentChanges</c> gets the second; see
/// <see cref="Analysis.WorkspaceEdits"/>. Exactly one of the two is set.
/// </summary>
public sealed record WorkspaceEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<TextEdit>>? Changes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TextDocumentEdit>? DocumentChanges { get; init; }
}

/// <summary>The edits of one document, for the version of it the server computed them on.</summary>
public sealed record TextDocumentEdit
{
    public required OptionalVersionedTextDocumentIdentifier TextDocument { get; init; }
    public required IReadOnlyList<TextEdit> Edits { get; init; }
}

/// <summary>A document and its version; the version is <c>null</c> for a document that is not open,
/// which is a statement ("no version applies") and so is written out.</summary>
public sealed record OptionalVersionedTextDocumentIdentifier
{
    public required string Uri { get; init; }
    public required int? Version { get; init; }
}

public sealed record CodeActionParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Range Range { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodeActionContext? Context { get; init; }
}

public sealed record CodeActionContext
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LspDiagnostic>? Diagnostics { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Only { get; init; }
}

/// <summary>A change offered at a place: its title, its kind and what it edits.</summary>
public sealed record CodeAction
{
    public required string Title { get; init; }
    public required string Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LspDiagnostic>? Diagnostics { get; init; }

    public bool IsPreferred { get; init; }

    /// <summary>What the action edits; absent on a disabled action, which offers nothing to apply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceEdit? Edit { get; init; }

    /// <summary>Why the action cannot be applied here, for a client that shows such actions greyed out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodeActionDisabled? Disabled { get; init; }
}

/// <summary>The reason a code action is shown but cannot be applied.</summary>
public sealed record CodeActionDisabled
{
    public required string Reason { get; init; }
}

public sealed record CodeActionOptions
{
    public required IReadOnlyList<string> CodeActionKinds { get; init; }
}

/// <summary>A command the client runs: its title, its name and what it is given.</summary>
public sealed record LspCommand
{
    public required string Title { get; init; }
    public required string Command { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Arguments { get; init; }
}

public sealed record CodeLens
{
    public required Range Range { get; init; }
    public required LspCommand Command { get; init; }
}

public sealed record CodeLensOptions
{
    public bool ResolveProvider => false;
}

public sealed record CodeLensParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

/// <summary>What <c>lyric/tests</c> answers: the package a document belongs to and the tests the
/// document holds, as <c>lyric test</c> names them.</summary>
public sealed record DocumentTests
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Root { get; init; }

    public required IReadOnlyList<DocumentTest> Tests { get; init; }
}

public sealed record DocumentTest
{
    public required string Name { get; init; }

    /// <summary><c>test</c> or <c>doc-test</c>.</summary>
    public required string Kind { get; init; }

    public required Range Range { get; init; }
}

public sealed record ExecuteCommandOptions
{
    public required IReadOnlyList<string> Commands { get; init; }
}

/// <summary>A command the client asks the server to run: <c>lyric.expand</c> with the URI of a
/// document.</summary>
public sealed record ExecuteCommandParams
{
    public required string Command { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Arguments { get; init; }
}

/// <summary>What <c>lyric.expand</c> answers: the module with its macros expanded, or why not.</summary>
public sealed record ExpandResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Refused { get; init; }
}

public sealed record WorkspaceSymbolParams
{
    public required string Query { get; init; }
}

/// <summary>
/// The FLAT symbol shape. Deprecated members are omitted; the container name is all it can say
/// about nesting, and that is enough for a list a user filters by name.
/// </summary>
public sealed record SymbolInformation
{
    public required string Name { get; init; }
    public required SymbolKind Kind { get; init; }
    public required Location Location { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContainerName { get; init; }
}

/// <summary>What makes the editor ask for completions without being told to.</summary>
public sealed record CompletionOptions
{
    public required IReadOnlyList<string> TriggerCharacters { get; init; }
    public bool ResolveProvider { get; init; }
}

/// <summary>
/// The icon an editor puts beside a completion. A closed enum of the protocol, as
/// <see cref="SymbolKind"/> is, and mapped with the same judgement.
/// </summary>
public enum CompletionItemKind
{
    Method = 2,
    Function = 3,
    Field = 5,
    Variable = 6,
    Class = 7,
    Interface = 8,
    Module = 9,
    Enum = 13,
    Keyword = 14,
    Snippet = 15,
    Constant = 21,
    Struct = 22,
    EnumMember = 20,
}

public sealed record CompletionItemLabelDetails
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

public sealed record CompletionItem
{
    public required string Label { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompletionItemLabelDetails? LabelDetails { get; init; }

    public required CompletionItemKind Kind { get; init; }

    /// <summary>The one-line hint beside the label. The declaring type or module, so two members of
    /// the same name are told apart before the documentation is opened.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>What was written above the declaration, if anything.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarkupContent? Documentation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SortText { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FilterText { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InsertText { get; init; }

    /// <summary><c>1</c> plain text, <c>2</c> snippet (<c>$1</c>/<c>$0</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InsertTextFormat { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Preselect { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? CommitCharacters { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? Tags { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TextEdit>? AdditionalTextEdits { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? Data { get; init; }
}

public sealed record CompletionContext
{
    public int TriggerKind { get; init; } = 1;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TriggerCharacter { get; init; }
}

public sealed record CompletionParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompletionContext? Context { get; init; }
}

/// <summary>Whether the declaration itself counts as one of the places a name occurs. The client
/// decides; the two questions are different and an editor asks both.</summary>
public sealed record ReferenceContext
{
    public required bool IncludeDeclaration { get; init; }
}

public sealed record ReferenceParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }
    public required ReferenceContext Context { get; init; }
}

/// <summary>
/// What kind of thing a symbol is, for the icon an editor puts beside it.
///
/// <para>A closed enum of the protocol, designed for other languages. Not every Lyric declaration
/// has an entry that fits; where none does, <see cref="Analysis.DocumentSymbolProvider"/> names the
/// one it chose and why.</para>
/// </summary>
public enum SymbolKind
{
    Namespace = 3,
    Class = 5,
    Method = 6,
    Field = 8,
    Enum = 10,
    Interface = 11,
    Function = 12,
    Constant = 14,
    EnumMember = 22,
    Struct = 23,
    TypeParameter = 26,
}

/// <summary>
/// One entry of a document's outline, with the entries declared inside it.
///
/// <para><see cref="SelectionRange"/> must be enclosed by <see cref="Range"/>: the first is what an
/// editor reveals, the second what it puts the cursor on. The two come from a declaration's span and
/// its name span, and that containment is a property the AST already guarantees.</para>
/// </summary>
public sealed record DocumentSymbol
{
    public required string Name { get; init; }

    public required SymbolKind Kind { get; init; }

    /// <summary>Everything the declaration covers, its body included.</summary>
    public required Range Range { get; init; }

    /// <summary>The name inside it.</summary>
    public required Range SelectionRange { get; init; }

    /// <summary>Omitted rather than sent empty: a client renders an expander for a present-but-empty
    /// array, and a struct with no members would look like one whose members failed to load.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DocumentSymbol>? Children { get; init; }
}

public sealed record DocumentSymbolParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

/// <summary>A place in a file. The answer to "where is this declared".</summary>
public sealed record Location
{
    public required string Uri { get; init; }
    public required Range Range { get; init; }
}

/// <summary>
/// The richer answer to the same question: what the jump reveals and what it selects, kept apart.
///
/// <para>A client that announces <c>linkSupport</c> gets this instead of a
/// <see cref="Location"/>. The gain is <see cref="TargetRange"/>: a peek widget shows the whole
/// declaration and puts the cursor on the name, where a plain location has to choose one of the
/// two.</para>
/// </summary>
public sealed record LocationLink
{
    /// <summary>The span the cursor came from. Left out — a client uses it to widen its own
    /// highlight, and the compiler's node under the cursor is not always the whole name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Range? OriginSelectionRange { get; init; }

    public required string TargetUri { get; init; }

    /// <summary>Everything the declaration covers, its body included.</summary>
    public required Range TargetRange { get; init; }

    /// <summary>The name inside it. Must be enclosed by <see cref="TargetRange"/>.</summary>
    public required Range TargetSelectionRange { get; init; }
}

/// <summary>What the client announces it can handle. Only the parts this server acts on.</summary>
public sealed record ClientCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextDocumentClientCapabilities? TextDocument { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceClientCapabilities? Workspace { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WindowClientCapabilities? Window { get; init; }
}

public sealed record WindowClientCapabilities
{
    /// <summary>Whether the client draws progress the server reports
    /// (<c>window/workDoneProgress/create</c>, <c>$/progress</c>).</summary>
    public bool WorkDoneProgress { get; init; }
}

public sealed record WorkspaceClientCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DidChangeWatchedFilesClientCapabilities? DidChangeWatchedFiles { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiagnosticWorkspaceClientCapabilities? Diagnostics { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiagnosticWorkspaceClientCapabilities? SemanticTokens { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiagnosticWorkspaceClientCapabilities? InlayHint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiagnosticWorkspaceClientCapabilities? CodeLens { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceEditClientCapabilities? WorkspaceEdit { get; init; }
}

public sealed record WorkspaceEditClientCapabilities
{
    /// <summary>Whether the client reads <c>documentChanges</c>, the versioned form of an edit.
    /// Absent means no.</summary>
    public bool DocumentChanges { get; init; }
}

public sealed record DiagnosticWorkspaceClientCapabilities
{
    /// <summary>Whether the client asks again when told to (<c>workspace/diagnostic/refresh</c>):
    /// what an edit in one file changes in another open one.</summary>
    public bool RefreshSupport { get; init; }
}

public sealed record DidChangeWatchedFilesClientCapabilities
{
    /// <summary>Whether the client accepts a watch registration at all. There is no static form:
    /// file watching exists only as a dynamic registration, so a client without this never learns
    /// that a file changed behind the editor.</summary>
    public bool DynamicRegistration { get; init; }
}

public sealed record TextDocumentClientCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DefinitionClientCapabilities? Definition { get; init; }

    /// <summary>Present where the client asks for a document's diagnostics itself; then they are
    /// not pushed for the documents it has open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? Diagnostic { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DocumentSymbolClientCapabilities? DocumentSymbol { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompletionClientCapabilities? Completion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodeActionClientCapabilities? CodeAction { get; init; }
}

public sealed record CodeActionClientCapabilities
{
    /// <summary>Whether the client shows an action that carries a reason it cannot be applied.</summary>
    public bool DisabledSupport { get; init; }
}

public sealed record CompletionClientCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompletionItemClientCapabilities? CompletionItem { get; init; }
}

public sealed record CompletionItemClientCapabilities
{
    public bool SnippetSupport { get; init; }
}

public sealed record DocumentSymbolClientCapabilities
{
    /// <summary>Whether the client reads the nested form. Absent means no, and this server then
    /// answers with nothing rather than with the flat form — see
    /// <see cref="Analysis.DocumentSymbolProvider"/>.</summary>
    public bool HierarchicalDocumentSymbolSupport { get; init; }
}

public sealed record DefinitionClientCapabilities
{
    /// <summary>Whether the client understands <see cref="LocationLink"/>. Absent means no: a
    /// client that never says so is one that would receive an object it cannot read.</summary>
    public bool LinkSupport { get; init; }
}

public sealed record InitializeParams
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClientCapabilities? Capabilities { get; init; }
}

public sealed record TextDocumentPositionParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }
}

/// <summary>Text with a declared format. Markdown, so a signature can be a fenced code block and
/// the client highlights it with the same grammar it uses for the file.</summary>
public sealed record MarkupContent
{
    public string Kind => "markdown";
    public required string Value { get; init; }
}

public sealed record Hover
{
    public required MarkupContent Contents { get; init; }

    /// <summary>What the answer is about. The editor underlines it, which is the only feedback the
    /// user gets that the cursor hit what they meant.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Range? Range { get; init; }
}

public sealed record ServerInfo
{
    public required string Name { get; init; }
    public required string Version { get; init; }
}

public sealed record InitializeResult
{
    public required ServerCapabilities Capabilities { get; init; }
    public required ServerInfo ServerInfo { get; init; }
}

public sealed record TextDocumentItem
{
    public required string Uri { get; init; }
    public required int Version { get; init; }
    public required string Text { get; init; }
}

public sealed record VersionedTextDocumentIdentifier
{
    public required string Uri { get; init; }
    public required int Version { get; init; }
}

public sealed record TextDocumentIdentifier
{
    public required string Uri { get; init; }
}

public sealed record DidOpenTextDocumentParams
{
    public required TextDocumentItem TextDocument { get; init; }
}

/// <summary>One change: <see cref="Text"/> in place of <see cref="Range"/>, or, without a range,
/// the entire document.</summary>
public sealed record TextDocumentContentChangeEvent
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Range? Range { get; init; }

    public required string Text { get; init; }
}

public sealed record DidChangeTextDocumentParams
{
    public required VersionedTextDocumentIdentifier TextDocument { get; init; }
    public required IReadOnlyList<TextDocumentContentChangeEvent> ContentChanges { get; init; }
}

public sealed record DidCloseTextDocumentParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

/// <summary>
/// One registration of the single kind this server makes. The protocol allows arbitrary
/// register options per method; typing them as the watched-files options rather than as a free
/// element keeps the one use checkable, and a second registration kind is a second member here.
/// </summary>
public sealed record Registration
{
    /// <summary>Chosen by the server; only needed again to unregister, which this server never
    /// does — the watches live exactly as long as the session.</summary>
    public required string Id { get; init; }

    public required string Method { get; init; }

    public required DidChangeWatchedFilesRegistrationOptions RegisterOptions { get; init; }
}

public sealed record RegistrationParams
{
    public required IReadOnlyList<Registration> Registrations { get; init; }
}

public sealed record DidChangeWatchedFilesRegistrationOptions
{
    public required IReadOnlyList<LspFileSystemWatcher> Watchers { get; init; }
}

/// <summary>The protocol calls this <c>FileSystemWatcher</c>; the prefix only keeps it apart from
/// <see cref="System.IO.FileSystemWatcher"/>, the same way <see cref="LspDiagnostic"/> does.
/// </summary>
public sealed record LspFileSystemWatcher
{
    /// <summary>Relative patterns need a base URI; the plain string form watches across every
    /// workspace folder, which is exactly what a server that discovers projects by path wants.
    /// </summary>
    public required string GlobPattern { get; init; }
}

public enum FileChangeType
{
    Created = 1,
    Changed = 2,
    Deleted = 3,
}

public sealed record FileEvent
{
    public required string Uri { get; init; }
    public required FileChangeType Type { get; init; }
}

public sealed record DidChangeWatchedFilesParams
{
    public required IReadOnlyList<FileEvent> Changes { get; init; }
}

public enum MessageType
{
    Error = 1,
    Warning = 2,
    Info = 3,
    Log = 4,
}

public sealed record LogMessageParams
{
    public required MessageType Type { get; init; }
    public required string Message { get; init; }
}

/// <summary>The id of a request the client no longer wants answered: a number or a string.</summary>
public sealed record CancelParams
{
    public System.Text.Json.JsonElement Id { get; init; }
}

/// <summary>Asks the client to create a progress token the server then reports on.</summary>
public sealed record WorkDoneProgressCreateParams
{
    public required string Token { get; init; }
}

/// <summary>A report on a progress token: <see cref="WorkDoneProgressBegin"/>,
/// <see cref="WorkDoneProgressReport"/> or <see cref="WorkDoneProgressEnd"/> as <see cref="Value"/>.</summary>
public sealed record ProgressParams
{
    public required string Token { get; init; }
    public required System.Text.Json.JsonElement Value { get; init; }
}

public sealed record WorkDoneProgressBegin
{
    public string Kind => "begin";
    public required string Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}

public sealed record WorkDoneProgressReport
{
    public string Kind => "report";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>0 to 100; a client draws a bar where it is given.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Percentage { get; init; }
}

public sealed record WorkDoneProgressEnd
{
    public string Kind => "end";
}

public enum DocumentHighlightKind
{
    Text = 1,
    Read = 2,
    Write = 3,
}

public sealed record DocumentHighlight
{
    public required Range Range { get; init; }
    public DocumentHighlightKind Kind { get; init; }
}

public sealed record SelectionRangeParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required IReadOnlyList<Position> Positions { get; init; }
}

public sealed record SelectionRange
{
    public required Range Range { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SelectionRange? Parent { get; init; }
}

public sealed record DocumentLinkParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

public sealed record DocumentLink
{
    public required Range Range { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tooltip { get; init; }
}

public sealed record CallHierarchyPrepareParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }
}

public sealed record CallHierarchyItem
{
    public required string Name { get; init; }
    public required SymbolKind Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    public required string Uri { get; init; }
    public required Range Range { get; init; }
    public required Range SelectionRange { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? Data { get; init; }
}

public sealed record CallHierarchyIncomingCallsParams
{
    public required CallHierarchyItem Item { get; init; }
}

public sealed record CallHierarchyIncomingCall
{
    public required CallHierarchyItem From { get; init; }
    public required IReadOnlyList<Range> FromRanges { get; init; }
}

public sealed record CallHierarchyOutgoingCallsParams
{
    public required CallHierarchyItem Item { get; init; }
}

public sealed record CallHierarchyOutgoingCall
{
    public required CallHierarchyItem To { get; init; }
    public required IReadOnlyList<Range> FromRanges { get; init; }
}

public sealed record TypeHierarchyPrepareParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }
}

public sealed record TypeHierarchyItem
{
    public required string Name { get; init; }
    public required SymbolKind Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    public required string Uri { get; init; }
    public required Range Range { get; init; }
    public required Range SelectionRange { get; init; }
}

public sealed record TypeHierarchySupertypesParams
{
    public required TypeHierarchyItem Item { get; init; }
}

public sealed record TypeHierarchySubtypesParams
{
    public required TypeHierarchyItem Item { get; init; }
}

public sealed record RenameFilesParams
{
    public required IReadOnlyList<FileRename> Files { get; init; }
}

public sealed record FileRename
{
    public required string OldUri { get; init; }
    public required string NewUri { get; init; }
}

public sealed record ExpandMacroParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public required Position Position { get; init; }
}

public sealed record ServerStatusResult
{
    public required string Version { get; init; }
    public required int OpenDocuments { get; init; }
    public required int AnalysedFiles { get; init; }
    public required int IndexedSymbols { get; init; }
    public required int CancelledRequests { get; init; }
    public required long PackageCacheHits { get; init; }
    public required long PackageCacheMisses { get; init; }
    public required long SyntaxCacheHits { get; init; }
    public long StdlibCacheHits { get; init; }
    public long StdlibCacheMisses { get; init; }
    public required double ManagedMemoryMb { get; init; }
    public required double AnalysisP50Ms { get; init; }
    public required double AnalysisP95Ms { get; init; }
    public required double CompletionP50Ms { get; init; }
    public required double CompletionP95Ms { get; init; }
    public double SignatureHelpP50Ms { get; init; }
    public double SignatureHelpP95Ms { get; init; }

    /// <summary>How many analyses were begun, withdrawn ones included.</summary>
    public long AnalysisStarts { get; init; }

    /// <summary>Where the compile behind a completion spends its time, per phase, over the same window
    /// as <see cref="CompletionP50Ms"/>.</summary>
    public QueryPhasesStatus CompletionPhases { get; init; } = new();

    /// <summary>The same for signature help.</summary>
    public QueryPhasesStatus SignatureHelpPhases { get; init; } = new();

    /// <summary>How many modules the module loader supplied to the last completion's compile.</summary>
    public int LastCompletionModulesLoaded { get; init; }
}

/// <summary>Latency percentiles of each phase of the compile behind one kind of query, in
/// milliseconds; a phase the compile did not run counts as zero.</summary>
public sealed record QueryPhasesStatus
{
    public PhaseLatency Std { get; init; } = new();
    public PhaseLatency Read { get; init; } = new();
    public PhaseLatency Parse { get; init; } = new();
    /// <summary>Choosing and attaching the modules of the package's last check; zero for a query
    /// that had none.</summary>
    public PhaseLatency Seed { get; init; } = new();
    public PhaseLatency Load { get; init; } = new();
    public PhaseLatency Resolve { get; init; } = new();
    public PhaseLatency Check { get; init; } = new();
}

public sealed record PhaseLatency
{
    public double P50Ms { get; init; }
    public double P95Ms { get; init; }
}

/// <summary>The method names this server reacts to, so a typo is a compile error rather than a
/// message that is silently never dispatched.</summary>
public static class LspMethods
{
    public const string Initialize = "initialize";
    public const string Initialized = "initialized";
    public const string Shutdown = "shutdown";
    public const string Exit = "exit";
    public const string CancelRequest = "$/cancelRequest";

    public const string DidOpen = "textDocument/didOpen";
    public const string DidChange = "textDocument/didChange";
    public const string DidClose = "textDocument/didClose";
    public const string DidSave = "textDocument/didSave";
    public const string Hover = "textDocument/hover";
    public const string Definition = "textDocument/definition";
    public const string TypeDefinition = "textDocument/typeDefinition";
    public const string Implementation = "textDocument/implementation";
    public const string DocumentSymbol = "textDocument/documentSymbol";
    public const string References = "textDocument/references";
    public const string DocumentHighlight = "textDocument/documentHighlight";
    public const string SelectionRange = "textDocument/selectionRange";
    public const string DocumentLink = "textDocument/documentLink";
    public const string PrepareCallHierarchy = "textDocument/prepareCallHierarchy";
    public const string CallHierarchyIncoming = "callHierarchy/incomingCalls";
    public const string CallHierarchyOutgoing = "callHierarchy/outgoingCalls";
    public const string PrepareTypeHierarchy = "textDocument/prepareTypeHierarchy";
    public const string TypeHierarchySupertypes = "typeHierarchy/supertypes";
    public const string TypeHierarchySubtypes = "typeHierarchy/subtypes";
    public const string Completion = "textDocument/completion";
    public const string CompletionResolve = "completionItem/resolve";

    public const string PrepareRename = "textDocument/prepareRename";
    public const string Rename = "textDocument/rename";
    public const string WorkspaceSymbol = "workspace/symbol";
    public const string SemanticTokensFull = "textDocument/semanticTokens/full";
    public const string SemanticTokensDelta = "textDocument/semanticTokens/full/delta";
    public const string SemanticTokensRange = "textDocument/semanticTokens/range";
    public const string SignatureHelp = "textDocument/signatureHelp";
    public const string FoldingRange = "textDocument/foldingRange";
    public const string InlayHint = "textDocument/inlayHint";
    public const string Formatting = "textDocument/formatting";
    public const string Diagnostic = "textDocument/diagnostic";
    public const string WorkspaceDiagnostic = "workspace/diagnostic";
    public const string CodeAction = "textDocument/codeAction";
    public const string ExecuteCommand = "workspace/executeCommand";
    public const string CodeLens = "textDocument/codeLens";
    public const string WillRenameFiles = "workspace/willRenameFiles";

    /// <summary>The tests of a document — the server's own request beside the protocol's.</summary>
    public const string Tests = "lyric/tests";

    /// <summary>Health, latency percentiles, and cache telemetry for diagnostics.</summary>
    public const string ServerStatus = "lyric/serverStatus";

    /// <summary>Expand the macro call/attribute at the given cursor position.</summary>
    public const string ExpandMacro = "lyric/expandMacro";

    /// <summary>The commands a test's lens gives the client to run: <c>lyric test -f</c> in the
    /// package's directory, as it is or under the debugger.</summary>
    public const string RunTest = "lyric.runTest";
    public const string DebugTest = "lyric.debugTest";

    /// <summary>The one command: the module of a document with its macros expanded.</summary>
    public const string ExpandCommand = "lyric.expand";
    public const string DiagnosticRefresh = "workspace/diagnostic/refresh";
    public const string SemanticTokensRefresh = "workspace/semanticTokens/refresh";
    public const string InlayHintRefresh = "workspace/inlayHint/refresh";
    public const string CodeLensRefresh = "workspace/codeLens/refresh";

    public const string DidChangeWatchedFiles = "workspace/didChangeWatchedFiles";

    public const string PublishDiagnostics = "textDocument/publishDiagnostics";
    public const string LogMessage = "window/logMessage";
    public const string RegisterCapability = "client/registerCapability";
    public const string WorkDoneProgressCreate = "window/workDoneProgress/create";
    public const string Progress = "$/progress";
}
