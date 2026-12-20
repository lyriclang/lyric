using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>
    /// The module to import for a member that a block adds to this receiver in a module the program
    /// loads nowhere — one of the standard library, or one of this package's files that nothing
    /// imports. <see cref="HiddenBlockMember"/> asks the modules the program has; this one the files.
    /// </summary>
    private DiagnosticNote? UnloadedBlockMember(LyrType receiver, string member)
    {
        if (_currentModule is not { } current) return null;
        var target = receiver switch
        {
            ArrayOf or SliceOf or InlineArrayOf => "[]",
            _ => TypeFacts.SymbolOf(receiver)?.Name ?? (receiver is PrimitiveType ? TypeFacts.Display(receiver) : null),
        };
        if (target is null) return null;
        bool Loaded(string module) => _comp.FindModule(module.Split('.')) is not null;

        string? found = null;
        if (RootOfModule(_comp.FindModule(["std", "core"])) is { } std && Path.GetFileName(std) == "std")
            found = UnloadedAdditions.Find(std, "std", member, target, Loaded);
        if (found is null && current.Path is { Length: > 0 } path && path[0] != "std" && RootOfModule(current) is { } own)
        {
            // the file of a module of the package, and the directory its package's modules start at
            var up = path.Length >= 2 ? path.Length - 2 : -1;
            var root = own;
            for (var i = 0; i < up; i++) root = Path.GetDirectoryName(root);
            if (root is not null && (path.Length >= 2 || Path.GetFileNameWithoutExtension(FileOfModule(current)) == Compilation.RootModuleFile))
                found = UnloadedAdditions.Find(root, path[0], member, target, Loaded);
        }
        if (found is null) return null;
        var message = $"'{member}' is added by a block in module '{found}', which no module of this program loads — write 'import {found};'";
        return ImportFix(found) is { } write ? DiagnosticNote.Suggest(message, write) : new DiagnosticNote(message) { Kind = NoteKind.Help };
    }

    private string? FileOfModule(ModuleSymbol? module)
    {
        if (module is null) return null;
        var file = _comp.AstOf(module).Span.File;
        return file.IsValid ? _comp.Sources.GetPath(file) : null;
    }

    /// <summary>The directory a module's file lies in.</summary>
    private string? RootOfModule(ModuleSymbol? module) => FileOfModule(module) is { } file ? Path.GetDirectoryName(file) : null;
}
