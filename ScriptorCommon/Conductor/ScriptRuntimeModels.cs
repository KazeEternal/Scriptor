using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using Scripts.Scriptor.Attributor;

namespace Scripts.Scriptor.Conductor
{
    public sealed record ScriptParameterDescriptor(
        string Name,
        Type ParameterType,
        string? DisplayName,
        string? Description,
        string? Usage,
        object? DefaultValue);

    public sealed record ScriptRoutineDescriptor(
        string Name,
        string? Description,
        MethodInfo Method,
        IReadOnlyList<ScriptParameterDescriptor> Parameters,
        RoutineSafety Safety = RoutineSafety.Unspecified,
        bool HiddenFromMcp = false)
    {
        /// <summary>Stays the same when the display name changes. Playlists, defaults and history refer to routines by it.</summary>
        public string Id => (Method.DeclaringType?.FullName ?? "<unknown>") + "." + Method.Name;
    }

    public static partial class ScriptRoutineDescriptorExtensions
    {
        public static string ToDisplayString(this ScriptRoutineDescriptor r) => r.Name;

        /// <summary>
        /// Converts text values to the routine's arguments, using a parameter's default where <paramref name="getText"/>
        /// returns null. {Name} is replaced from <paramref name="variables"/> first, so the routine gets finished values and
        /// has no need to know about variables.
        /// </summary>
        public static bool TryBindArguments(
            this ScriptRoutineDescriptor routine,
            Func<ScriptParameterDescriptor, string?> getText,
            out IReadOnlyList<object?> arguments,
            out IReadOnlyList<string> errors,
            ScriptVariables? variables = null)
        {
            var values = new List<object?>();
            var problems = new List<string>();
            foreach (var parameter in routine.Parameters)
            {
                var supplied = getText(parameter);
                var text = supplied ?? parameter.GetDefaultText();
                if (parameter.FindProblem(text, variables) is { } problem)
                {
                    problems.Add($"{parameter.GetDisplayName()}: {problem}");
                    continue;
                }

                text = (variables ?? ScriptVariables.Empty).Expand(text);
                if (ParameterValues.TryConvert(parameter.ParameterType, text, out var value))
                {
                    values.Add(value);
                    continue;
                }

                var shown = parameter.IsSecret() ? "The value" : $"\"{text}\"";
                problems.Add(text.Length == 0
                    ? $"{parameter.GetDisplayName()} needs a value: {ParameterValues.DescribeType(parameter.ParameterType)}."
                    : $"{shown} isn't valid for {parameter.GetDisplayName()}, which needs {ParameterValues.DescribeType(parameter.ParameterType)}.");
            }

            arguments = values;
            errors = problems;
            return problems.Count == 0;
        }

        /// <summary>
        /// A path with an unknown {Name} would create a folder called that, so it is refused. In other text the braces may
        /// mean something else, and are left alone.
        /// </summary>
        public static string? FindProblem(this ScriptParameterDescriptor parameter, string text, ScriptVariables? variables)
        {
            var type = parameter.ParameterType;
            var isPath = type == typeof(System.IO.FileInfo) || type == typeof(System.IO.DirectoryInfo)
                || parameter.HasUiHint("file") || parameter.HasUiHint("folder") || parameter.HasUiHint("directory");
            var missing = isPath ? ScriptVariables.FindReferences(text).FirstOrDefault(name => variables?.ContainsKey(name) != true) : null;
            return missing == null ? null : $"There is no variable named {missing}. Add it in Settings, under Variables.";
        }

        public static Dictionary<string, ScriptRoutineDescriptor> RoutinesById(this ScriptRuntimeSnapshot? snapshot)
        {
            var routines = new Dictionary<string, ScriptRoutineDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (var routine in snapshot?.Collections.SelectMany(collection => collection.Routines) ?? Array.Empty<ScriptRoutineDescriptor>())
            {
                routines[routine.Id] = routine;
            }

            return routines;
        }
    }

    public sealed record ScriptCollectionDescriptor(
        string Name,
        string? Description,
        Type CollectionType,
        IReadOnlyList<ScriptRoutineDescriptor> Routines,
        string? Group = null);

    public sealed record ScriptPackageDependency(string PackageId, string? Version);

    public sealed record ScriptRuntimeSnapshot(
        IReadOnlyList<ScriptCollectionDescriptor> Collections,
        IReadOnlyList<ScriptPackageDependency> PackageDependencies);

    public sealed record ScriptExecutionResult(
        bool IsSuccess,
        string ExecutionScopeId,
        DateTimeOffset StartedAt,
        IScriptContext Context,
        Exception? Exception,
        TimeSpan Duration,
        bool IsCanceled = false)
    {
        public RunStatus Status => IsCanceled ? RunStatus.Canceled : IsSuccess ? RunStatus.Succeeded : RunStatus.Failed;

        public string? ErrorMessage => IsSuccess ? null
            : IsCanceled ? "Stopped."
            : Exception?.Message ?? "The routine reported a failure.";
    }

    [JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
    public enum RunStatus
    {
        Running,
        Succeeded,
        Failed,
        Canceled,
        Skipped,
    }

    public sealed record ScriptCompilationDiagnostic(
        string Id,
        string Message,
        string Severity,
        string? FilePath,
        int? Line,
        int? Column);

    public sealed record ScriptCompilationResult(
        bool Succeeded,
        IReadOnlyList<ScriptCompilationDiagnostic> Diagnostics,
        string AssemblyPath);
}
