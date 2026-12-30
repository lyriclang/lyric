using Lyric.Compiler;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;
using Lyric5.Toolchain;

namespace Lyric5.Build;

/// <summary>
/// The front end of a program, kept between the builds of one process (<c>build --watch</c>, <c>run --watch</c>): a
/// build goes on from the model the check before it left — the editor's way: the text of each module that changed is taken
/// in place (<see cref="IncrementalCheck"/>), and what follows the check (the sites, the deprecations, the lints, the lowering)
/// runs over it again (<see cref="SourceCompiler.LowerChecked"/>) — instead of reading, resolving and checking every module.
/// What it makes is what a build from nothing makes: the same C and the same findings, which the tests hold it to.
///
/// <para>Where it cannot be sure, the program is built whole, in the same process: the manifests or the set of files
/// changed, a file that was read by <c>embed</c>, a module the model does not know on disk, a program that expands macros, an
/// edit the check refuses to take in place (an <c>extend</c> block that changed, most of the modules depending on the one
/// edited, a reader's error), another profile or target, or <see cref="Limit"/> edits since the last time it was built whole —
/// what the model keeps grows with each edit.</para>
/// </summary>
public sealed class CarriedProgram
{
    private SemanticModel? _model;
    private DiagnosticEngine? _said;
    private SourceManager? _sources;
    private string _shape = "";
    private string _settings = "";
    private IReadOnlyList<(string File, string Key)> _embedded = [];
    private bool _edited;

    /// <summary>How many edits the model takes before the program is built whole again.</summary>
    public int Limit { get; init; } = 100;

    /// <summary>Builds made from nothing, and builds that went on from the model, and why the last did not.</summary>
    public int Whole { get; private set; }
    public int Carried { get; private set; }
    public string WhyWhole { get; private set; } = "no build before";

    /// <summary>The edits taken in the model since it was made.</summary>
    public int Edits { get; private set; }

    /// <summary>The front end's answer for the program as it is on disk now; <c>null</c> where the program is refused, after its
    /// findings were said on <paramref name="error"/>.</summary>
    internal CompileResult? Compile(Project project, TextWriter error, BuildProfile profile, Target target, string toolchain)
    {
        var options = Pipeline.OptionsFor(project, profile, target);
        var settings = Pipeline.Key(Pipeline.FactsOf(target, profile).ToString(), project.LintArgs.Fingerprint, profile.Name,
            profile.OverflowChecks ? "checked" : "wrapping", profile.DenyWarnings ? "deny" : "", profile.Opt.ToString(), toolchain);
        var shape = Pipeline.ShapeKey(project);
        var why = WhyNot(shape, settings);
        if (why is null)
        {
            if (GoOn(options, error, out var result)) return result;
            why = WhyWhole;
        }
        return Fresh(project, options, shape, settings, error, why);
    }

    private string? WhyNot(string shape, string settings)
    {
        if (_model is null) return "no model";
        if (shape != _shape) return "the manifests or the files of the program changed";
        if (settings != _settings) return "another profile, target or lint level";
        if (Edits >= Limit) return $"{Edits} edits were taken in the model";
        foreach (var (file, key) in _embedded)
            if (!File.Exists(file) || Pipeline.FileKey(file) != key) return "a file that is embedded changed";
        return null;
    }

    private bool GoOn(CompilerOptions options, TextWriter error, out CompileResult? result)
    {
        result = null;
        var model = _model!;
        var sources = _sources!;
        var changed = new List<(ModuleSymbol Module, string Text)>();
        foreach (var module in model.Compilation.Modules)
        {
            var file = model.Compilation.AstOf(module).Span.File;
            var path = sources.GetPath(file);
            if (path.StartsWith(Pipeline.StdlibRoot, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(path)) { Drop("a module is not a file on disk"); return false; }
            var text = File.ReadAllText(path);
            if (text != sources.GetText(file)) changed.Add((module, text));
        }
        var types = model.Types;
        foreach (var (module, text) in changed.OrderBy(c => c.Module.FullName, StringComparer.Ordinal))
        {
            IncrementalResult applied;
            try { applied = IncrementalCheck.Apply(model.Compilation, model.Binding, _said!, types, module, text, "watch", warnings: false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Drop("an edit failed in the model: " + e.Message);
                return false;
            }
            if (!applied.Done)
            {
                // refused before the model was changed: it is as it was, and still the text of an earlier build
                if (!applied.Kept) Drop("an edit was not taken in the model: " + applied.Fallback);
                else WhyWhole = "an edit was not taken in the model: " + applied.Fallback;
                return false;
            }
            types = applied.Types;
            Edits++;
            _edited = true;
        }
        model = model with { Types = types };
        _model = model;
        var lowered = SourceCompiler.LowerChecked(model, sources, _said!.Fork(), options, warnings: _edited);
        Carried++;
        WhyWhole = "";
        result = Pipeline.Judge(lowered, error, null);
        return true;
    }

    private CompileResult? Fresh(Project project, CompilerOptions options, string shape, string settings, TextWriter error, string why)
    {
        Drop(why);
        Whole++;
        using var phases = new StatusProgress();
        var checkedOnly = SourceCompiler.Lower(Pipeline.SourceOf(project), options with { Carry = true, Progress = phases });
        phases.Dispose();
        if (checkedOnly.Model is not { } model)
        {
            // refused before there was a check to keep: its findings
            Pipeline.ReportProfile(checkedOnly);
            checkedOnly.Render(error);
            return null;
        }
        if (MacroExpander.Sites(model.Compilation).Count == 0)
        {
            _model = model;
            _said = checkedOnly.Diagnostics;
            _sources = checkedOnly.Sources;
            _shape = shape;
            _settings = settings;
            _edited = false;
            Edits = 0;
        }
        else WhyWhole = "the program expands macros";
        var lowered = SourceCompiler.LowerChecked(model, checkedOnly.Sources, checkedOnly.Diagnostics.Fork(), options, warnings: false);
        // what embed read is part of what the model stands on
        if (_model is not null)
            _embedded = [.. lowered.Embedded.Where(File.Exists).Select(f => (f, Pipeline.FileKey(f)))];
        return Pipeline.Judge(lowered, error, null);
    }

    private void Drop(string why)
    {
        _model = null; _said = null; _sources = null; _embedded = [];
        WhyWhole = why;
    }
}
