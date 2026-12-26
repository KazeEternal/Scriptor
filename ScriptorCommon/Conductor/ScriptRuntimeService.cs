using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.XPath;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Scripts.Scriptor;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Historator;

namespace Scripts.Scriptor.Conductor
{
    public sealed class ScriptRuntimeService : IDisposable
    {
        private static readonly TimeSpan ReloadDebounce = TimeSpan.FromMilliseconds(500);

        /// <summary>The same usings the generated Visual Studio project adds, so a script that compiles there compiles here.</summary>
        private static readonly SyntaxTree ImplicitUsings = CSharpSyntaxTree.ParseText(
            """
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """,
            new CSharpParseOptions(LanguageVersion.Preview),
            encoding: Encoding.UTF8);

        private readonly object _gate = new();
        private readonly Timer _debounceTimer;
        private readonly List<MetadataReference> _metadataReferences = new();
        private readonly List<string> _packageAssemblyPaths = new();
        private FileSystemWatcher? _watcher;
        private ScriptAssemblyLoadContext? _loadContext;
        private Assembly? _scriptAssembly;
        private string? _lastAssemblyPath;
        private bool _disposed;
        private string? _lastPackageDependencySignature;

        /// <param name="variables">Where {Name} values come from. Leave it out for the ones in Settings.</param>
        public ScriptRuntimeService(string scriptsRoot, VariableStore? variables = null)
        {
            if (string.IsNullOrWhiteSpace(scriptsRoot))
            {
                throw new ArgumentException("Scripts root cannot be null or whitespace.", nameof(scriptsRoot));
            }

            ScriptsRoot = scriptsRoot;
            ScriptsAssemblyPath = Path.Combine(ScriptsRoot, ".scriptor", "CompiledScripts");
            History = new RunHistory(ScriptsRoot);
            Variables = variables ?? new VariableStore();
            _debounceTimer = new Timer(_ => ReloadScripts(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            BuildMetadataReferences();
        }

        public string ScriptsRoot { get; }

        public string ScriptsAssemblyPath { get; }

        public ScriptRuntimeSnapshot? CurrentSnapshot { get; private set; }

        /// <summary>Errors and warnings from the latest compile, including files that were left out.</summary>
        public IReadOnlyList<ScriptCompilationDiagnostic> LastDiagnostics { get; private set; } = Array.Empty<ScriptCompilationDiagnostic>();

        public RunHistory History { get; }

        public VariableStore Variables { get; }

        /// <summary>
        /// Compiles without optimizing, so breakpoints stop on the right line and variables can be inspected. Applies from
        /// the next reload. Line numbers in errors work either way.
        /// </summary>
        public bool CompileForDebugging { get; set; }

        /// <summary>Recorded in the history as what started a run.</summary>
        public string RunSource { get; set; } = "App";

        /// <summary>Raised after a compile that produced routines. Some files may still have been left out: see <see cref="LastDiagnostics"/>.</summary>
        public event EventHandler<ScriptRuntimeSnapshot>? ScriptsReloaded;

        public event EventHandler<IReadOnlyList<ScriptCompilationDiagnostic>>? CompilationFailed;

        /// <summary>Recompiles when a script changes. Call <see cref="ReloadScripts"/> for the first load.</summary>
        public void StartWatching()
        {
            ThrowIfDisposed();

            Directory.CreateDirectory(ScriptsRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(ScriptsAssemblyPath)!);

            if (_watcher != null)
            {
                return;
            }

            _watcher = new FileSystemWatcher(ScriptsRoot, "*.cs")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                EnableRaisingEvents = false
            };

            _watcher.Changed += OnScriptsChanged;
            _watcher.Created += OnScriptsChanged;
            _watcher.Deleted += OnScriptsChanged;
            _watcher.Renamed += OnScriptsChanged;

            _watcher.EnableRaisingEvents = true;
        }

        public void StopWatching()
        {
            ThrowIfDisposed();

            if (_watcher == null)
            {
                return;
            }

            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnScriptsChanged;
            _watcher.Created -= OnScriptsChanged;
            _watcher.Deleted -= OnScriptsChanged;
            _watcher.Renamed -= OnScriptsChanged;
            _watcher.Dispose();
            _watcher = null;
        }

        public ScriptCompilationResult ReloadScripts()
        {
            ThrowIfDisposed();

            ScriptCompilationResult compilationResult;
            string? oldAssemblyPath = null;
            lock (_gate)
            {
                BuildMetadataReferences();
                compilationResult = CompileScripts();
                LastDiagnostics = compilationResult.Diagnostics;
                if (!compilationResult.Succeeded)
                {
                    CompilationFailed?.Invoke(this, compilationResult.Diagnostics);
                    return compilationResult;
                }

                if (compilationResult.Diagnostics.Any(d => string.Equals(d.Severity, DiagnosticSeverity.Error.ToString(), StringComparison.OrdinalIgnoreCase)))
                {
                    CompilationFailed?.Invoke(this, compilationResult.Diagnostics);
                }

                var newContext = new ScriptAssemblyLoadContext(compilationResult.AssemblyPath, _packageAssemblyPaths);
                var assembly = LoadAssemblyIntoContext(newContext, compilationResult.AssemblyPath);
                var snapshot = BuildSnapshot(assembly);

                var oldContext = _loadContext;
                oldAssemblyPath = _lastAssemblyPath;
                _loadContext = newContext;
                _scriptAssembly = assembly;
                _lastAssemblyPath = compilationResult.AssemblyPath;
                CurrentSnapshot = snapshot;

                ScriptsReloaded?.Invoke(this, snapshot);

                if (oldContext != null)
                {
                    oldContext.Unload();
                }
            }

            TriggerUnloadCleanup();
            DeleteOldAssembly(oldAssemblyPath);
            DeleteOldAssembly(compilationResult.AssemblyPath);
            DeleteOldAssembly(GetSymbolPath(compilationResult.AssemblyPath));
            return compilationResult;
        }

        /// <param name="playlist">Name of the playlist this run is part of, for the history.</param>
        public async Task<ScriptExecutionResult> ExecuteRoutineAsync(
            ScriptRoutineDescriptor routine,
            IReadOnlyList<object?> arguments,
            string? executionScopeId = null,
            CancellationToken cancellationToken = default,
            string? playlist = null)
        {
            ThrowIfDisposed();

            if (routine == null)
            {
                throw new ArgumentNullException(nameof(routine));
            }

            var scopeId = string.IsNullOrWhiteSpace(executionScopeId) ? Guid.NewGuid().ToString("N") : executionScopeId;
            using var output = new RunOutput(scopeId);
            var result = await Task.Run(() => ExecuteRoutineCoreAsync(routine, arguments, scopeId, Variables.GetValues(), cancellationToken), CancellationToken.None).ConfigureAwait(false);

            History.Add(
                new RunRecord
                {
                    Id = scopeId,
                    RoutineId = routine.Id,
                    RoutineName = routine.Name,
                    Source = RunSource,
                    Playlist = playlist,
                    StartedAt = result.StartedAt,
                    DurationSeconds = Math.Round(result.Duration.TotalSeconds, 3),
                    Status = result.Status,
                    Error = result.ErrorMessage == null ? null : Logger.Hide(result.ErrorMessage),
                    Parameters = DescribeArguments(routine, arguments),
                },
                result.Exception == null || result.IsCanceled
                    ? output.GetText()
                    : output.GetText() + "\n--- Exception ---\n" + Logger.Hide(result.Exception.ToString()),
                result.Exception == null || result.IsCanceled
                    ? output.GetDetails()
                    : output.GetDetails().Append(new RunLine(DateTimeOffset.Now, Logger.LogLevel.Error, Logger.Hide(result.Exception.ToString()))).ToList());
            return result;
        }

        private static Dictionary<string, string> DescribeArguments(ScriptRoutineDescriptor routine, IReadOnlyList<object?> arguments)
        {
            var values = new Dictionary<string, string>();
            for (var i = 0; i < Math.Min(routine.Parameters.Count, arguments.Count); i++)
            {
                var parameter = routine.Parameters[i];
                var text = ParameterValues.Format(arguments[i]);
                values[parameter.GetDisplayName()] = parameter.IsSecret() && text.Length > 0 ? RunHistory.Redacted : Logger.Hide(text);
            }

            return values;
        }

        /// <summary>Compiles the scripts with one file's contents replaced, without loading or saving anything.</summary>
        public IReadOnlyList<ScriptCompilationDiagnostic> CheckScript(string path, string content)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                BuildMetadataReferences();
                var fullPath = Path.GetFullPath(path);
                var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
                var trees = EnumerateScriptFiles()
                    .Where(file => !string.Equals(Path.GetFullPath(file), fullPath, StringComparison.OrdinalIgnoreCase))
                    .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), parseOptions, file))
                    .Append(CSharpSyntaxTree.ParseText(content, parseOptions, fullPath));
                return CreateCompilation(trees).GetDiagnostics()
                    .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)
                    .Select(ToDiagnostic)
                    .Where(diagnostic => string.Equals(diagnostic.FilePath, fullPath, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        /// <summary>
        /// The errors that would appear if this file had other contents, or were gone when <paramref name="content"/> is null.
        /// Errors that are there already don't count.
        /// </summary>
        internal IReadOnlyList<ScriptCompilationDiagnostic> FindNewErrors(string path, string? content)
        {
            lock (_gate)
            {
                BuildMetadataReferences();
                var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
                var before = EnumerateScriptFiles().Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), parseOptions, file)).ToList();
                var after = before.Where(tree => tree.FilePath != path).ToList();
                if (content != null)
                {
                    after.Add(CSharpSyntaxTree.ParseText(content, parseOptions, path));
                }

                var known = GetErrors(before).Select(error => (error.FilePath, error.Id, error.Message)).ToHashSet();
                return GetErrors(after).Where(error => !known.Contains((error.FilePath, error.Id, error.Message))).ToList();
            }

            IEnumerable<ScriptCompilationDiagnostic> GetErrors(IEnumerable<SyntaxTree> trees) => CreateCompilation(trees).GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(ToDiagnostic);
        }

        /// <summary>The script files under the root, leaving out build output and Scriptor's own folder.</summary>
        public IEnumerable<string> EnumerateScriptFiles()
        {
            if (!Directory.Exists(ScriptsRoot))
            {
                return Array.Empty<string>();
            }

            return Directory.EnumerateFiles(ScriptsRoot, "*.cs", SearchOption.AllDirectories).Where(IsScriptFile);
        }

        private bool IsScriptFile(string path)
        {
            var folders = Path.GetRelativePath(ScriptsRoot, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
            return !folders.Any(folder =>
                folder.Equals(".scriptor", StringComparison.OrdinalIgnoreCase)
                || folder.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || folder.Equals("obj", StringComparison.OrdinalIgnoreCase));
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            StopWatching();
            _debounceTimer.Dispose();
            _loadContext?.Unload();
            _disposed = true;
            TriggerUnloadCleanup();
        }

        private void OnScriptsChanged(object sender, FileSystemEventArgs e)
        {
            if (IsScriptFile(e.FullPath))
            {
                ScheduleReload();
            }
        }

        private void ScheduleReload()
        {
            _debounceTimer.Change(ReloadDebounce, Timeout.InfiniteTimeSpan);
        }

        private static async Task<ScriptExecutionResult> ExecuteRoutineCoreAsync(
            ScriptRoutineDescriptor routine,
            IReadOnlyList<object?> arguments,
            string scopeId,
            ScriptVariables variables,
            CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            var start = DateTimeOffset.Now;
            var context = new IScriptContext(cancellationToken)
            {
                Name = routine.Name,
                IsSuccess = true,
                Variables = variables,
            };

            try
            {
                using var scope = Logger.BeginScope(scopeId);
                cancellationToken.ThrowIfCancellationRequested();
                using var stopNotice = cancellationToken.Register(() =>
                {
                    using var noticeScope = Logger.BeginScope(scopeId);
                    Logger.Write(Logger.LogLevel.Warning, SupportsCancellation(routine) || context.CancellationObserved
                        ? "Stopping..."
                        : "Stop requested, but this routine doesn't check for it, so it will run to the end.");
                });

                var method = routine.Method;
                var methodParameters = method.GetParameters();
                var invokeArgs = new List<object?>(methodParameters.Length);
                var userArgIndex = 0;

                foreach (var parameter in methodParameters)
                {
                    if (parameter.ParameterType == typeof(IScriptContext))
                    {
                        invokeArgs.Add(context);
                        continue;
                    }

                    if (parameter.ParameterType == typeof(CancellationToken))
                    {
                        invokeArgs.Add(cancellationToken);
                        continue;
                    }

                    if (userArgIndex >= arguments.Count)
                    {
                        throw new ArgumentException("Not enough arguments provided for the routine.", nameof(arguments));
                    }

                    invokeArgs.Add(arguments[userArgIndex]);
                    userArgIndex++;
                }

                if (method.ReturnType == typeof(void) && method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "This routine is 'async void', so Scriptor can't tell when it finishes or fails. Change it to 'async Task'.");
                }

                object? instance = method.IsStatic ? null : Activator.CreateInstance(method.DeclaringType!);
                switch (method.Invoke(instance, invokeArgs.ToArray()))
                {
                    case Task task:
                        await task.ConfigureAwait(false);
                        break;
                    case ValueTask valueTask:
                        await valueTask.ConfigureAwait(false);
                        break;
                    case { } returned when returned.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(ValueTask<>):
                        await ((Task)type.GetMethod(nameof(ValueTask<int>.AsTask))!.Invoke(returned, null)!).ConfigureAwait(false);
                        break;
                }

                stopwatch.Stop();
                return new ScriptExecutionResult(context.IsSuccess, scopeId, start, context, null, stopwatch.Elapsed);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                context.IsSuccess = false;
                var actualException = ex is TargetInvocationException { InnerException: not null }
                    ? ex.InnerException
                    : ex;
                var canceled = cancellationToken.IsCancellationRequested && IsCancellation(actualException);
                return new ScriptExecutionResult(false, scopeId, start, context, actualException, stopwatch.Elapsed, canceled);
            }
        }

        private static bool IsCancellation(Exception exception)
        {
            return exception is OperationCanceledException
                || exception is AggregateException aggregate && aggregate.Flatten().InnerExceptions.All(inner => inner is OperationCanceledException);
        }

        private static bool SupportsCancellation(ScriptRoutineDescriptor routine)
        {
            return routine.Method.GetParameters().Any(parameter => parameter.ParameterType == typeof(CancellationToken));
        }

        private ScriptCompilationResult CompileScripts()
        {
            Directory.CreateDirectory(ScriptsAssemblyPath);
            var scriptFiles = EnumerateScriptFiles().ToList();

            var fullAttempt = CompileFiles(scriptFiles);
            if (fullAttempt.Succeeded)
            {
                return fullAttempt;
            }

            var failedFiles = fullAttempt.Diagnostics
                .Where(d => string.Equals(d.Severity, DiagnosticSeverity.Error.ToString(), StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(d.FilePath))
                .Select(d => d.FilePath!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var survivingFiles = scriptFiles
                .Where(file => !failedFiles.Contains(file))
                .ToList();

            if (survivingFiles.Count == 0)
            {
                return fullAttempt;
            }

            var partialAttempt = CompileFiles(survivingFiles);
            if (!partialAttempt.Succeeded)
            {
                return fullAttempt;
            }

            var excludedDiagnostics = failedFiles.Select(file => new ScriptCompilationDiagnostic(
                "SCRIPT_EXCLUDED",
                $"Excluded script file due to compile errors: {Path.GetFileName(file)}",
                DiagnosticSeverity.Error.ToString(),
                file,
                null,
                null)).ToList();

            var fullAttemptErrorsForExcludedFiles = fullAttempt.Diagnostics
                .Where(d =>
                    string.Equals(d.Severity, DiagnosticSeverity.Error.ToString(), StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(d.FilePath) &&
                    failedFiles.Contains(d.FilePath!))
                .ToList();

            var combinedDiagnostics = partialAttempt.Diagnostics
                .Concat(fullAttemptErrorsForExcludedFiles)
                .Concat(excludedDiagnostics)
                .ToList();
            return partialAttempt with { Diagnostics = combinedDiagnostics };
        }

        private ScriptCompilationResult CompileFiles(IReadOnlyList<string> scriptFiles)
        {
            if (scriptFiles.Count == 0)
            {
                return new ScriptCompilationResult(false, new[]
                {
                    new ScriptCompilationDiagnostic("SCRIPT0001", "No script files were found to compile.", DiagnosticSeverity.Error.ToString(), null, null, null)
                }, string.Empty);
            }

            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var syntaxTrees = scriptFiles
                .Select(path => ParseForDebugging(path, parseOptions))
                .ToList();

            var compilation = CreateCompilation(syntaxTrees);

            var outputPath = Path.Combine(ScriptsAssemblyPath, $"CompiledScripts.{Guid.NewGuid():N}.dll");
            using var assemblyStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            using var symbolStream = new FileStream(GetSymbolPath(outputPath), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            var emitResult = compilation.Emit(assemblyStream, symbolStream, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));

            var diagnostics = emitResult.Diagnostics
                .Where(diagnostic => diagnostic.Severity != DiagnosticSeverity.Hidden)
                .Select(ToDiagnostic)
                .ToList();

            return new ScriptCompilationResult(emitResult.Success, diagnostics, outputPath);
        }

        private static string GetSymbolPath(string assemblyPath) => Path.ChangeExtension(assemblyPath, ".pdb");

        /// <summary>
        /// Keeps the file's full path and a checksum of its exact bytes in the symbols. A debugger needs both to match a
        /// breakpoint in the editor to the running code.
        /// </summary>
        private static SyntaxTree ParseForDebugging(string path, CSharpParseOptions options)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return CSharpSyntaxTree.ParseText(SourceText.From(stream, checksumAlgorithm: SourceHashAlgorithm.Sha256), options, Path.GetFullPath(path));
        }

        private CSharpCompilation CreateCompilation(IEnumerable<SyntaxTree> syntaxTrees)
        {
            return CSharpCompilation.Create(
                "Scriptor.DynamicScripts",
                syntaxTrees.Prepend(ImplicitUsings),
                _metadataReferences,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: CompileForDebugging ? OptimizationLevel.Debug : OptimizationLevel.Release,
                    nullableContextOptions: NullableContextOptions.Annotations));
        }

        private static ScriptCompilationDiagnostic ToDiagnostic(Diagnostic diagnostic)
        {
            var location = diagnostic.Location.GetMappedLineSpan();
            return new ScriptCompilationDiagnostic(
                diagnostic.Id,
                diagnostic.GetMessage(),
                diagnostic.Severity.ToString(),
                location.Path,
                location.StartLinePosition.Line + 1,
                location.StartLinePosition.Character + 1);
        }

        private ScriptRuntimeSnapshot BuildSnapshot(Assembly assembly)
        {
            var collectionType = typeof(IScriptCollection);
            var collections = new List<ScriptCollectionDescriptor>();
            var dependencies = new List<ScriptPackageDependency>();

            AddDependenciesFromAttributes(assembly.GetCustomAttributes<ScriptPackageDependencyAttribute>(), dependencies);

            foreach (var type in assembly.GetTypes().Where(t => collectionType.IsAssignableFrom(t) && t != collectionType))
            {
                AddDependenciesFromAttributes(type.GetCustomAttributes<ScriptPackageDependencyAttribute>(), dependencies);
                var collectionName = type.GetCustomAttribute<ScriptCollectionNameAttribute>()?.Name ?? type.Name;
                var collectionDescription = type.GetCustomAttribute<ScriptCollectionDescriptionAttribute>()?.Description;

                var routines = new List<ScriptRoutineDescriptor>();
                var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(method =>
                        !method.IsSpecialName &&
                        (
                            method.GetCustomAttributes(typeof(ScriptRoutineAttribute), true).Length > 0 ||
                            method.GetParameters().Any(parameter => parameter.ParameterType == typeof(IScriptContext))
                        ))
                    .ToList();

                foreach (var method in methods)
                {
                    AddDependenciesFromAttributes(method.GetCustomAttributes<ScriptPackageDependencyAttribute>(), dependencies);
                    var routineAttribute = method.GetCustomAttributes(typeof(ScriptRoutineAttribute), true)
                        .OfType<ScriptRoutineAttribute>()
                        .FirstOrDefault();

                    var routineName = routineAttribute?.Name ?? method.Name;
                    var routineDescription = routineAttribute?.Description ?? string.Empty;

                    var parameters = new List<ScriptParameterDescriptor>();
                    foreach (var parameter in method.GetParameters())
                    {
                        if (parameter.ParameterType == typeof(IScriptContext) || parameter.ParameterType == typeof(CancellationToken))
                        {
                            continue;
                        }

                        var paramAttribute = parameter.GetCustomAttribute<ParameterAttribute>();
                        parameters.Add(new ScriptParameterDescriptor(
                            parameter.Name ?? string.Empty,
                            parameter.ParameterType,
                            paramAttribute?.Name,
                            paramAttribute?.Description,
                            paramAttribute?.Usage,
                            paramAttribute?.Default ?? GetDeclaredDefault(parameter)));
                    }

                    routines.Add(new ScriptRoutineDescriptor(
                        routineName,
                        routineDescription,
                        method,
                        parameters,
                        GetSafety(routineAttribute, routineDescription),
                        method.IsDefined(typeof(McpHiddenAttribute), false) || type.IsDefined(typeof(McpHiddenAttribute), false)));
                }

                var group = type.GetCustomAttribute<ScriptCollectionGroupAttribute>()?.Name;
                collections.Add(new ScriptCollectionDescriptor(collectionName, collectionDescription, type, routines, string.IsNullOrWhiteSpace(group) ? null : group.Trim()));
            }

            var distinctDependencies = dependencies
                .DistinctBy(dependency => (dependency.PackageId, dependency.Version))
                .ToList();

            return new ScriptRuntimeSnapshot(collections, distinctDependencies);
        }

        /// <summary>The default written in the C# signature, as in <c>int retries = 3</c>.</summary>
        private static object? GetDeclaredDefault(ParameterInfo parameter)
        {
            if (!parameter.HasDefaultValue || parameter.DefaultValue is null or DBNull)
            {
                return null;
            }

            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            return type.IsEnum ? Enum.ToObject(type, parameter.DefaultValue) : parameter.DefaultValue;
        }

        private static RoutineSafety GetSafety(ScriptRoutineAttribute? attribute, string description)
        {
            if (attribute != null && attribute.Safety != RoutineSafety.Unspecified)
            {
                return attribute.Safety;
            }

            // Scripts written before Safety existed warn in capitals at the start of the description.
            return Regex.IsMatch(description, "^\\s*(DANGEROUS|DESTRUCTIVE)\\b") ? RoutineSafety.Destructive : RoutineSafety.Unspecified;
        }

        private static void AddDependenciesFromAttributes(
            IEnumerable<ScriptPackageDependencyAttribute> attributes,
            ICollection<ScriptPackageDependency> target)
        {
            foreach (var attribute in attributes)
            {
                if (string.IsNullOrWhiteSpace(attribute.PackageId))
                {
                    continue;
                }

                target.Add(new ScriptPackageDependency(attribute.PackageId, attribute.Version));
            }
        }

        private void BuildMetadataReferences()
        {
            _metadataReferences.Clear();
            _packageAssemblyPaths.Clear();
            var assemblyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddAssembly(Assembly assembly)
            {
                if (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location))
                {
                    return;
                }

                if (assemblyPaths.Add(assembly.Location))
                {
                    _metadataReferences.Add(MetadataReference.CreateFromFile(assembly.Location));
                }
            }

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                AddAssembly(assembly);
            }

            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
            {
                foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        if (!assemblyPaths.Add(path))
                        {
                            continue;
                        }

                        _metadataReferences.Add(MetadataReference.CreateFromFile(path));
                    }
                    catch
                    {
                    }
                }
            }

            AddAssembly(typeof(HttpClient).Assembly);
            AddAssembly(typeof(WebClient).Assembly);
            AddAssembly(typeof(ZipFile).Assembly);
            AddAssembly(typeof(Regex).Assembly);
            AddAssembly(typeof(Parallel).Assembly);
            AddAssembly(typeof(Enumerable).Assembly);
            AddAssembly(typeof(XmlReader).Assembly);
            AddAssembly(typeof(XPathExpression).Assembly);

            var packageDependencies = DiscoverPackageDependenciesFromScripts();
            if (packageDependencies.Count > 0)
            {
                Logger.WriteLine(
                    Logger.LogLevel.Event,
                    "Detected script package dependencies: {0}",
                    string.Join(", ", packageDependencies.Select(d => string.IsNullOrWhiteSpace(d.Version) ? d.PackageId : $"{d.PackageId} ({d.Version})")));
            }
            AddPackageAssemblyReferences(packageDependencies, assemblyPaths);

            var htmlAgilityPack = TryLoadAssembly("HtmlAgilityPack");
            if (htmlAgilityPack != null)
            {
                AddAssembly(htmlAgilityPack);
            }
        }

        private IReadOnlyList<ScriptPackageDependency> DiscoverPackageDependenciesFromScripts()
        {
            if (!Directory.Exists(ScriptsRoot))
            {
                return Array.Empty<ScriptPackageDependency>();
            }

            var regex = new Regex("ScriptPackageDependency\\s*\\(\\s*\"(?<id>[^\"]+)\"(?:\\s*,\\s*\"(?<version>[^\"]+)\")?", RegexOptions.Compiled);
            var results = new Dictionary<string, ScriptPackageDependency>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in EnumerateScriptFiles())
            {
                var content = File.ReadAllText(file);
                var matches = regex.Matches(content);
                foreach (Match match in matches)
                {
                    if (!match.Success)
                    {
                        continue;
                    }

                    var id = match.Groups["id"].Value.Trim();
                    var version = match.Groups["version"].Success ? match.Groups["version"].Value.Trim() : null;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    results[id] = new ScriptPackageDependency(id, string.IsNullOrWhiteSpace(version) ? null : version);
                }
            }

            return results.Values.ToList();
        }

        private void AddPackageAssemblyReferences(
            IReadOnlyList<ScriptPackageDependency> dependencies,
            ISet<string> assemblyPaths)
        {
            if (dependencies.Count == 0)
            {
                return;
            }

            var signature = string.Join("|", dependencies
                .OrderBy(d => d.PackageId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.Version, StringComparer.OrdinalIgnoreCase)
                .Select(d => $"{d.PackageId}:{d.Version}"));

            if (!string.Equals(_lastPackageDependencySignature, signature, StringComparison.OrdinalIgnoreCase))
            {
                var restored = RestoreScriptPackageProject(dependencies);
                if (!restored)
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "Package restore did not complete successfully. Script package references may be unavailable.");
                }
                _lastPackageDependencySignature = signature;
            }

            var globalPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrWhiteSpace(globalPackages))
            {
                globalPackages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            }

            if (!Directory.Exists(globalPackages))
            {
                Logger.WriteLine(Logger.LogLevel.Warning, "NuGet package cache directory not found: {0}", globalPackages);
                return;
            }

            foreach (var dependency in dependencies)
            {
                var packageRoot = Path.Combine(globalPackages, dependency.PackageId.ToLowerInvariant());
                if (!Directory.Exists(packageRoot))
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "Package not found in cache after restore: {0}", dependency.PackageId);
                    continue;
                }

                var versionFolder = ResolvePackageVersionFolder(packageRoot, dependency.Version);
                if (versionFolder == null)
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "Unable to resolve package version folder for: {0}", dependency.PackageId);
                    continue;
                }

                var libFolder = ResolveBestLibFolder(versionFolder);
                if (libFolder == null)
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "No compatible lib folder found for package: {0}", dependency.PackageId);
                    continue;
                }

                Logger.WriteLine(Logger.LogLevel.Event, "Resolved package '{0}' to '{1}'", dependency.PackageId, libFolder);

                var addedReferenceCount = 0;
                var mappedRuntimeCount = 0;

                foreach (var dll in Directory.EnumerateFiles(libFolder, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (!_packageAssemblyPaths.Contains(dll, StringComparer.OrdinalIgnoreCase))
                        {
                            _packageAssemblyPaths.Add(dll);
                            mappedRuntimeCount++;
                        }

                        if (assemblyPaths.Add(dll))
                        {
                            _metadataReferences.Add(MetadataReference.CreateFromFile(dll));
                            addedReferenceCount++;
                        }
                    }
                    catch
                    {
                    }
                }

                Logger.WriteLine(
                    Logger.LogLevel.Event,
                    "Added {0} package compile reference(s), mapped {1} runtime assembly path(s) for {2}.",
                    addedReferenceCount,
                    mappedRuntimeCount,
                    dependency.PackageId);
            }
        }

        private bool RestoreScriptPackageProject(IReadOnlyList<ScriptPackageDependency> dependencies)
        {
            try
            {
                Logger.WriteLine(Logger.LogLevel.Event, "Restoring script package dependencies ({0})...", dependencies.Count);
                var generated = ScriptProjectGenerator.EnsureScriptProject(
                    ScriptsRoot,
                    dependencies,
                    commonProjectPath: null,
                    commonAssemblyPath: typeof(Logger).Assembly.Location);

                Logger.WriteLine(Logger.LogLevel.Event, "Generated/updated script package project: {0}", generated.ProjectPath);

                var startInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"restore \"{generated.ProjectPath}\"",
                    WorkingDirectory = Path.GetDirectoryName(generated.ProjectPath) ?? ScriptsRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var process = Process.Start(startInfo);
                if (process == null)
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "Failed to start 'dotnet restore' process.");
                    return false;
                }

                // Read both streams while it runs: waiting first hangs once either one fills its buffer.
                var outputTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                var output = outputTask.GetAwaiter().GetResult();
                var error = errorTask.GetAwaiter().GetResult();

                if (!string.IsNullOrWhiteSpace(output))
                {
                    Logger.WriteLine(Logger.LogLevel.Event, "dotnet restore output: {0}", output.Trim());
                }

                if (process.ExitCode != 0)
                {
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        Logger.WriteLine(Logger.LogLevel.Error, "dotnet restore failed: {0}", error.Trim());
                    }

                    Logger.WriteLine(Logger.LogLevel.Error, "dotnet restore exit code: {0}", process.ExitCode);

                    return false;
                }

                if (!string.IsNullOrWhiteSpace(error))
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "dotnet restore warnings: {0}", error.Trim());
                }

                Logger.WriteLine(Logger.LogLevel.Event, "Package restore completed successfully.");
                return true;
            }
            catch (Exception ex)
            {
                Logger.WriteLine(Logger.LogLevel.Error, "Package restore failed with exception: {0}", ex.Message);
                return false;
            }
        }

        private static string? ResolvePackageVersionFolder(string packageRoot, string? requestedVersion)
        {
            if (!string.IsNullOrWhiteSpace(requestedVersion))
            {
                var exact = Path.Combine(packageRoot, requestedVersion);
                if (Directory.Exists(exact))
                {
                    return exact;
                }
            }

            return Directory.EnumerateDirectories(packageRoot)
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static string? ResolveBestLibFolder(string versionFolder)
        {
            var libRoot = Path.Combine(versionFolder, "lib");
            if (!Directory.Exists(libRoot))
            {
                return null;
            }

            var priorities = new[]
            {
                "net10.0",
                "net9.0",
                "net8.0",
                "net7.0",
                "net6.0",
                "netstandard2.1",
                "netstandard2.0"
            };

            foreach (var tfm in priorities)
            {
                var candidate = Path.Combine(libRoot, tfm);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Directory.EnumerateDirectories(libRoot)
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static Assembly? TryLoadAssembly(string name)
        {
            try
            {
                return Assembly.Load(new AssemblyName(name));
            }
            catch
            {
                return null;
            }
        }

        private void TriggerUnloadCleanup()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static void DeleteOldAssembly(string? assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath))
            {
                return;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (File.Exists(assemblyPath))
                    {
                        File.Delete(assemblyPath);
                    }

                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(100);
                }
                catch (IOException)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private static Assembly LoadAssemblyIntoContext(AssemblyLoadContext context, string assemblyPath)
        {
            // From memory, so the files aren't locked and can be deleted.
            using var assembly = new MemoryStream(File.ReadAllBytes(assemblyPath));
            using var symbols = new MemoryStream(File.ReadAllBytes(GetSymbolPath(assemblyPath)));
            return context.LoadFromStream(assembly, symbols);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ScriptRuntimeService));
            }
        }

        private sealed class ScriptAssemblyLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyDependencyResolver _resolver;
            private readonly Dictionary<string, string> _packageAssemblyMap;
            private readonly HashSet<string> _unresolvedAssemblyNames = new(StringComparer.OrdinalIgnoreCase);

            public ScriptAssemblyLoadContext(string mainAssemblyPath, IEnumerable<string> packageAssemblyPaths)
                : base(isCollectible: true)
            {
                _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
                _packageAssemblyMap = packageAssemblyPaths
                    .GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            }

            protected override Assembly? Load(AssemblyName assemblyName)
            {
                var resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
                if (resolvedPath != null)
                {
                    return LoadFromAssemblyPath(resolvedPath);
                }

                if (_packageAssemblyMap.TryGetValue(assemblyName.Name ?? string.Empty, out var packagePath))
                {
                    Logger.WriteLine(Logger.LogLevel.Event, "Loading package assembly '{0}' from '{1}'", assemblyName.Name ?? "<unknown>", packagePath);
                    return LoadFromAssemblyPath(packagePath);
                }

                var name = assemblyName.Name ?? string.Empty;
                if (name.Length > 0 &&
                    !string.Equals(name, "ScriptorCommon", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "System", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase) &&
                    _unresolvedAssemblyNames.Add(name))
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "Assembly load unresolved in script context: {0}", name);
                }

                return null;
            }
        }
    }
}
