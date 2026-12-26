using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Scripts.Scriptor.Conductor
{
    /// <summary>What deleting would do. Nothing has changed yet.</summary>
    public sealed class RemovalPlan
    {
        public required string Name { get; init; }
        public required string FilePath { get; init; }

        /// <summary>What the file will contain, or null when the whole file goes.</summary>
        public string? NewContent { get; init; }

        public required IReadOnlyList<ScriptRoutineDescriptor> Routines { get; init; }

        /// <summary>Why it can't be done, or null.</summary>
        public string? Problem { get; init; }

        internal Encoding Encoding { get; init; } = new UTF8Encoding(false);
    }

    /// <summary>Something that was deleted and can be put back.</summary>
    public sealed class DeletedScript
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;

        /// <summary>Relative to the scripts folder.</summary>
        public string FilePath { get; set; } = string.Empty;

        public bool WholeFile { get; set; }
        public DateTimeOffset DeletedAt { get; set; }

        /// <summary>The file as it was left, to notice edits made since.</summary>
        public string? RemainingContentHash { get; set; }
    }

    /// <summary>
    /// Deletes collections and routines from their source files. The original is always kept in
    /// <c>.scriptor/deleted</c>, and nothing is deleted that other scripts need to compile.
    /// </summary>
    public sealed class ScriptRemover
    {
        private readonly ScriptRuntimeService _runtime;

        public ScriptRemover(ScriptRuntimeService runtime)
        {
            _runtime = runtime;
            Folder = Path.Combine(runtime.ScriptsRoot, ".scriptor", "deleted");
        }

        public string Folder { get; }

        public RemovalPlan PlanCollection(ScriptCollectionDescriptor collection)
        {
            if (!TryFind(collection.CollectionType, out var file, out var declarations, out var problem))
            {
                return Refuse(collection.Name, collection.Routines, problem);
            }

            // The file goes when nothing else in it can be run. Its helper types go too; the compile check below
            // notices if another file uses them.
            var typesInFile = file.Root.DescendantNodes().OfType<TypeDeclarationSyntax>().Select(GetFullName).ToHashSet();
            var others = (_runtime.CurrentSnapshot?.Collections ?? Array.Empty<ScriptCollectionDescriptor>())
                .Any(other => other.CollectionType != collection.CollectionType && typesInFile.Contains(other.CollectionType.FullName!));
            var content = others ? Cut(file.Text, declarations) : null;
            return Check(collection.Name, file, content, collection.Routines);
        }

        public RemovalPlan PlanRoutine(ScriptCollectionDescriptor collection, ScriptRoutineDescriptor routine)
        {
            if (!TryFind(collection.CollectionType, out var file, out var declarations, out var problem))
            {
                return Refuse(routine.Name, new[] { routine }, problem);
            }

            var count = routine.Method.GetParameters().Length;
            var methods = declarations.SelectMany(type => type.Members.OfType<MethodDeclarationSyntax>())
                .Where(method => method.Identifier.ValueText == routine.Method.Name && method.ParameterList.Parameters.Count == count)
                .ToList();
            return methods.Count == 1
                ? Check(routine.Name, file, Cut(file.Text, methods), new[] { routine })
                : Refuse(routine.Name, new[] { routine }, $"{Path.GetFileName(file.Path)} has {methods.Count} methods that could be this one, so it has to be removed by hand.");
        }

        /// <summary>Where the collection or routine is written, for opening it in an editor. The line counts from 1.</summary>
        public (string Path, int Line)? Locate(ScriptCollectionDescriptor collection, ScriptRoutineDescriptor? routine = null)
        {
            if (!TryFind(collection.CollectionType, out var file, out var declarations, out _))
            {
                return null;
            }

            var method = routine == null ? null : declarations.SelectMany(type => type.Members.OfType<MethodDeclarationSyntax>())
                .FirstOrDefault(member => member.Identifier.ValueText == routine.Method.Name);
            var position = method?.Identifier.SpanStart ?? declarations[0].Identifier.SpanStart;
            return (file.Path, file.Text.AsSpan(0, position).Count('\n') + 1);
        }

        public void Apply(RemovalPlan plan)
        {
            if (plan.Problem != null)
            {
                throw new InvalidOperationException(plan.Problem);
            }

            var record = new DeletedScript
            {
                Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),
                Name = plan.Name,
                FilePath = Path.GetRelativePath(_runtime.ScriptsRoot, plan.FilePath),
                WholeFile = plan.NewContent == null,
                DeletedAt = DateTimeOffset.Now,
                RemainingContentHash = plan.NewContent == null ? null : Hash(plan.NewContent),
            };

            // The copy is on disk before the original is touched. Not named .cs, so it is never compiled.
            Directory.CreateDirectory(Folder);
            File.Copy(plan.FilePath, GetCopyPath(record));
            JsonFile.Write(Path.Combine(Folder, record.Id + ".json"), record);
            if (plan.NewContent == null)
            {
                File.Delete(plan.FilePath);
            }
            else
            {
                File.WriteAllText(plan.FilePath, plan.NewContent, plan.Encoding);
            }
        }

        /// <summary>Newest first.</summary>
        public IReadOnlyList<DeletedScript> ListDeleted()
        {
            return !Directory.Exists(Folder)
                ? Array.Empty<DeletedScript>()
                : Directory.EnumerateFiles(Folder, "*.json")
                    .Select(JsonFile.Read<DeletedScript>)
                    .OfType<DeletedScript>()
                    .Where(record => File.Exists(GetCopyPath(record)))
                    .OrderByDescending(record => record.DeletedAt)
                    .ToList();
        }

        /// <summary>Puts it back and returns null, or returns why it can't.</summary>
        public string? Restore(DeletedScript record)
        {
            var target = Path.Combine(_runtime.ScriptsRoot, record.FilePath);
            if (record.WholeFile ? File.Exists(target) : !File.Exists(target) || Hash(File.ReadAllText(target)) != record.RemainingContentHash)
            {
                return record.WholeFile
                    ? $"There is a new {record.FilePath} now. The deleted one is in {GetCopyPath(record)}."
                    : $"{record.FilePath} has changed since, and restoring would undo those changes. The version from before is in {GetCopyPath(record)}.";
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(GetCopyPath(record), target, overwrite: true);
            File.Delete(GetCopyPath(record));
            File.Delete(Path.Combine(Folder, record.Id + ".json"));
            return null;
        }

        private string GetCopyPath(DeletedScript record) => Path.Combine(Folder, $"{record.Id}-{Path.GetFileName(record.FilePath)}.bak");

        private RemovalPlan Check(string name, SourceFile file, string? content, IReadOnlyList<ScriptRoutineDescriptor> routines)
        {
            var errors = _runtime.FindNewErrors(file.Path, content);
            var problem = errors.Count == 0 ? null
                : $"Other code needs it: {string.Join("; ", errors.Take(3).Select(error => $"{Path.GetFileName(error.FilePath)}, line {error.Line}: {error.Message}"))}";
            return new RemovalPlan { Name = name, FilePath = file.Path, NewContent = content, Routines = routines, Problem = problem, Encoding = file.Encoding };
        }

        private static RemovalPlan Refuse(string name, IReadOnlyList<ScriptRoutineDescriptor> routines, string problem) =>
            new() { Name = name, FilePath = string.Empty, Routines = routines, Problem = problem };

        private bool TryFind(Type type, out SourceFile file, out List<TypeDeclarationSyntax> declarations, out string problem)
        {
            var found = new List<(SourceFile File, List<TypeDeclarationSyntax> Declarations)>();
            foreach (var path in _runtime.EnumerateScriptFiles())
            {
                using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                if (!text.Contains(type.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                var root = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
                var matching = root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(node => GetFullName(node) == type.FullName).ToList();
                if (matching.Count > 0)
                {
                    found.Add((new SourceFile(path, text, root, reader.CurrentEncoding), matching));
                }
            }

            (file, declarations) = found.FirstOrDefault();
            problem = found.Count == 0 ? "Its source file wasn't found." : "It is spread over several files, so it has to be removed by hand.";
            return found.Count == 1;
        }

        private static string GetFullName(TypeDeclarationSyntax node)
        {
            var name = node.Identifier.ValueText;
            for (var parent = node.Parent; parent != null; parent = parent.Parent)
            {
                name = parent switch
                {
                    TypeDeclarationSyntax type => type.Identifier.ValueText + "+" + name,
                    BaseNamespaceDeclarationSyntax space => space.Name + "." + name,
                    _ => name,
                };
            }

            return name;
        }

        /// <summary>Takes out the nodes with the comments above them, and leaves every other character as it was.</summary>
        private static string Cut(string text, IEnumerable<SyntaxNode> nodes)
        {
            foreach (var span in nodes.Select(node => node.FullSpan).OrderByDescending(span => span.Start))
            {
                text = text.Remove(span.Start, span.Length);
            }

            return text;
        }

        private static string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        private sealed record SourceFile(string Path, string Text, SyntaxNode Root, Encoding Encoding);
    }
}
