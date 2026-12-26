using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Scripts.Scriptor.Conductor
{
    public sealed record ScriptProjectGenerationResult(
        bool Succeeded,
        string ProjectPath,
        string? SolutionPath,
        IReadOnlyList<string> Messages);

    public static class ScriptProjectGenerator
    {
        private const string SolutionName = "ScriptorScripts";
        private const string ProjectId = "{8F0B7B9A-52C5-4C0E-9E0F-6C1D5B1A7E42}";

        /// <summary>
        /// Makes the scripts folder itself a project to open in Visual Studio, so that a class added there is saved where
        /// Scriptor finds it. The project and solution are written once and are yours to change; what depends on this PC is
        /// in <c>.scriptor/ScriptProject</c> and rewritten every time.
        /// </summary>
        /// <param name="scriptorExecutable">Started by F5, so that breakpoints in scripts work.</param>
        /// <returns>The path of the solution.</returns>
        public static string EnsureVisualStudioProject(
            string scriptsRoot,
            IReadOnlyList<ScriptPackageDependency> dependencies,
            string commonAssemblyPath,
            string? scriptorExecutable)
        {
            var generated = Path.Combine(scriptsRoot, ".scriptor", "ScriptProject");
            Directory.CreateDirectory(generated);
            var items = new StringBuilder();
            items.AppendLine("<Project>");
            items.AppendLine("  <!-- Written by Scriptor each time the solution is opened from it. Changes here are lost. -->");
            items.AppendLine("  <ItemGroup>");
            items.AppendLine($"    <Reference Include=\"ScriptorCommon\"><HintPath>{EscapeXml(commonAssemblyPath)}</HintPath></Reference>");
            foreach (var dependency in dependencies.Where(d => !string.IsNullOrWhiteSpace(d.PackageId)).OrderBy(d => d.PackageId, StringComparer.OrdinalIgnoreCase))
            {
                items.AppendLine($"    <PackageReference Include=\"{EscapeXml(dependency.PackageId)}\" Version=\"{EscapeXml(string.IsNullOrWhiteSpace(dependency.Version) ? "*" : dependency.Version!)}\" />");
            }

            items.AppendLine("  </ItemGroup>");
            items.AppendLine("</Project>");
            File.WriteAllText(Path.Combine(generated, "Scriptor.targets"), items.ToString());

            WriteIfMissing(Path.Combine(scriptsRoot, SolutionName + ".csproj"), """
                <Project>
                  <!-- Build output stays out of the scripts folder. -->
                  <PropertyGroup>
                    <BaseIntermediateOutputPath>$(MSBuildProjectDirectory)/.scriptor/ScriptProject/vs/obj/</BaseIntermediateOutputPath>
                    <BaseOutputPath>$(MSBuildProjectDirectory)/.scriptor/ScriptProject/vs/bin/</BaseOutputPath>
                  </PropertyGroup>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>annotations</Nullable>
                    <LangVersion>preview</LangVersion>
                    <EnableDefaultNoneItems>false</EnableDefaultNoneItems>
                  </PropertyGroup>
                  <Import Project=".scriptor/ScriptProject/Scriptor.targets" Condition="Exists('.scriptor/ScriptProject/Scriptor.targets')" />
                  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
                </Project>
                """);

            var solution = Path.Combine(scriptsRoot, SolutionName + ".sln");
            var solutionText = $$"""

                Microsoft Visual Studio Solution File, Format Version 12.00
                # Visual Studio Version 18
                VisualStudioVersion = 18.0.0.0
                MinimumVisualStudioVersion = 10.0.40219.1
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "{{SolutionName}}", "{{SolutionName}}.csproj", "{{ProjectId}}"
                EndProject
                Global
                	GlobalSection(SolutionConfigurationPlatforms) = preSolution
                		Debug|Any CPU = Debug|Any CPU
                		Release|Any CPU = Release|Any CPU
                	EndGlobalSection
                	GlobalSection(ProjectConfigurationPlatforms) = postSolution
                		{{ProjectId}}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                		{{ProjectId}}.Debug|Any CPU.Build.0 = Debug|Any CPU
                		{{ProjectId}}.Release|Any CPU.ActiveCfg = Release|Any CPU
                		{{ProjectId}}.Release|Any CPU.Build.0 = Release|Any CPU
                	EndGlobalSection
                EndGlobal

                """.ReplaceLineEndings();

            // Double-clicking the file opens the version named in it. The first ones named 2022, which can't build .NET 10.
            var earlierText = solutionText.Replace("Version 18", "Version 17").Replace("18.0.0.0", "17.0.31912.275");
            if (!File.Exists(solution) || File.ReadAllText(solution).ReplaceLineEndings() == earlierText)
            {
                File.WriteAllText(solution, solutionText);
            }

            if (scriptorExecutable != null)
            {
                WriteLaunchProfile(Path.Combine(scriptsRoot, "Properties", "launchSettings.json"), scriptorExecutable);
            }

            return solution;
        }

        /// <summary>Sets the "Scriptor" profile, which F5 uses, and leaves any others alone.</summary>
        private static void WriteLaunchProfile(string path, string executable)
        {
            JsonNode? settings = null;
            try
            {
                settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
            }
            catch (JsonException)
            {
                return; // Being edited by hand. Leave it.
            }

            settings ??= new JsonObject();
            if (settings["profiles"] is not JsonObject profiles)
            {
                settings["profiles"] = profiles = new JsonObject();
            }

            if (profiles["Scriptor"] is JsonObject existing && (string?)existing["executablePath"] == executable)
            {
                return;
            }

            profiles["Scriptor"] = new JsonObject
            {
                ["commandName"] = "Executable",
                ["executablePath"] = executable,
                ["workingDirectory"] = Path.GetDirectoryName(executable),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }

        /// <summary>Creates a script with one routine and returns its path. The name becomes the title and the class name.</summary>
        public static string CreateScript(string scriptsRoot, string title)
        {
            var className = string.Concat(title.Split(title.Where(c => !char.IsAsciiLetterOrDigit(c)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries)
                .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
            className = (className.Length == 0 || char.IsAsciiDigit(className[0]) ? "Script" : string.Empty) + className;
            className = className.EndsWith("Scripts", StringComparison.Ordinal) ? className : className + "Scripts";
            var path = Path.Combine(scriptsRoot, className + ".cs");
            if (File.Exists(path))
            {
                throw new IOException($"{Path.GetFileName(path)} already exists.");
            }

            var text = title.Replace("\\", "\\\\").Replace("\"", "\\\"");
            File.WriteAllText(path, $$"""
                using Scripts.Scriptor;
                using Scripts.Scriptor.Attributor;

                namespace Scripts.Scripting
                {
                    [ScriptCollectionName("{{text}}")]
                    [ScriptCollectionDescription("What these routines are for.")]
                    public class {{className}} : IScriptCollection
                    {
                        [ScriptRoutine("New Routine", "What this routine does.", Safety = RoutineSafety.Normal)]
                        public static void NewRoutine(
                            IScriptContext context,
                            [Parameter("Folder", "Where to work.", defaultValue: "")] DirectoryInfo folder)
                        {
                            Logger.WriteLine(Logger.LogLevel.Event, "Working in {0}", folder);
                        }
                    }
                }

                """.ReplaceLineEndings());
            return path;
        }

        private static void WriteIfMissing(string path, string content)
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, content.ReplaceLineEndings());
            }
        }

        private static string EscapeXml(string value) => System.Security.SecurityElement.Escape(value);

        public static ScriptProjectGenerationResult EnsureScriptProject(
            string scriptsRoot,
            IReadOnlyList<ScriptPackageDependency> dependencies,
            string? commonProjectPath = null,
            string? commonAssemblyPath = null,
            string solutionName = "ScriptorScripts")
        {
            if (string.IsNullOrWhiteSpace(scriptsRoot))
            {
                throw new ArgumentException("Scripts root cannot be null or whitespace.", nameof(scriptsRoot));
            }

            var messages = new List<string>();
            var projectRoot = Path.Combine(scriptsRoot, ".scriptor", "ScriptProject");
            Directory.CreateDirectory(projectRoot);

            var projectPath = Path.Combine(projectRoot, "ScriptorScripts.csproj");
            WriteProject(projectPath, dependencies, commonProjectPath, commonAssemblyPath);
            messages.Add($"Generated project at {projectPath}.");

            string? solutionPath = null;
            try
            {
                solutionPath = EnsureSolution(projectRoot, projectPath, solutionName, messages);
            }
            catch (Exception ex)
            {
                messages.Add($"Failed to generate solution: {ex.Message}");
            }

            return new ScriptProjectGenerationResult(true, projectPath, solutionPath, messages);
        }

        private static void WriteProject(
            string projectPath,
            IReadOnlyList<ScriptPackageDependency> dependencies,
            string? commonProjectPath,
            string? commonAssemblyPath)
        {
            var builder = new StringBuilder();
            builder.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
            builder.AppendLine("  <PropertyGroup>");
            builder.AppendLine("    <TargetFramework>net10.0</TargetFramework>");
            builder.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
            builder.AppendLine("    <Nullable>enable</Nullable>");
            builder.AppendLine("    <LangVersion>preview</LangVersion>");
            builder.AppendLine("  </PropertyGroup>");

            if (!string.IsNullOrWhiteSpace(commonProjectPath))
            {
                builder.AppendLine("  <ItemGroup>");
                builder.AppendLine($"    <ProjectReference Include=\"{Escape(commonProjectPath)}\" />");
                builder.AppendLine("  </ItemGroup>");
            }
            else if (!string.IsNullOrWhiteSpace(commonAssemblyPath))
            {
                builder.AppendLine("  <ItemGroup>");
                builder.AppendLine("    <Reference Include=\"ScriptorCommon\">");
                builder.AppendLine($"      <HintPath>{Escape(commonAssemblyPath)}</HintPath>");
                builder.AppendLine("    </Reference>");
                builder.AppendLine("  </ItemGroup>");
            }

            if (dependencies.Count > 0)
            {
                builder.AppendLine("  <ItemGroup>");
                foreach (var dependency in dependencies.OrderBy(d => d.PackageId))
                {
                    if (string.IsNullOrWhiteSpace(dependency.PackageId))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(dependency.Version))
                    {
                        builder.AppendLine($"    <PackageReference Include=\"{Escape(dependency.PackageId)}\" />");
                    }
                    else
                    {
                        builder.AppendLine($"    <PackageReference Include=\"{Escape(dependency.PackageId)}\" Version=\"{Escape(dependency.Version!)}\" />");
                    }
                }

                builder.AppendLine("  </ItemGroup>");
            }

            builder.AppendLine("  <ItemGroup>");
            builder.AppendLine("    <Compile Include=\"../../**/*.cs\" Exclude=\"../../.scriptor/**/*.cs\" Link=\"%(RecursiveDir)%(Filename)%(Extension)\" />");
            builder.AppendLine("  </ItemGroup>");

            builder.AppendLine("</Project>");
            File.WriteAllText(projectPath, builder.ToString());
        }

        private static string? EnsureSolution(
            string projectRoot,
            string projectPath,
            string solutionName,
            ICollection<string> messages)
        {
            var slnPath = Path.Combine(projectRoot, $"{solutionName}.sln");
            var solutionPath = ResolveExistingSolutionPath(projectRoot, solutionName);
            if (!File.Exists(slnPath))
            {
                RunDotNetCommand(projectRoot, $"new sln --name {solutionName} --format sln", messages);
                solutionPath = ResolveExistingSolutionPath(projectRoot, solutionName);
            }

            if (solutionPath == null)
            {
                RunDotNetCommand(projectRoot, $"new sln --name {solutionName}", messages);
                solutionPath = ResolveExistingSolutionPath(projectRoot, solutionName);
            }

            if (solutionPath == null)
            {
                messages.Add($"Unable to locate generated solution file for '{solutionName}'.");
                return null;
            }

            RunDotNetCommand(projectRoot, $"sln \"{solutionPath}\" add \"{projectPath}\"", messages);
            return solutionPath;
        }

        private static string? ResolveExistingSolutionPath(string projectRoot, string solutionName)
        {
            var slnPath = Path.Combine(projectRoot, $"{solutionName}.sln");
            if (File.Exists(slnPath))
            {
                return slnPath;
            }

            var slnxPath = Path.Combine(projectRoot, $"{solutionName}.slnx");
            if (File.Exists(slnxPath))
            {
                return slnxPath;
            }

            return null;
        }

        private static void RunDotNetCommand(string workingDirectory, string arguments, ICollection<string> messages)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                messages.Add($"Failed to run dotnet {arguments}.");
                return;
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();

            if (!string.IsNullOrWhiteSpace(output))
            {
                messages.Add(output.Trim());
            }

            if (!string.IsNullOrWhiteSpace(error))
            {
                messages.Add(error.Trim());
            }
        }

        private static string Escape(string value) => value.Replace("\"", "&quot;");
    }
}
