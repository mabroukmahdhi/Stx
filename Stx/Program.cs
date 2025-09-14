using System.CommandLine;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Stx;

internal class Program
{
    private string safeItemNameSingular = "";
    private string safeItemNamePlural = "";
    private string parameterSafeItemNamePluralLower = "";
    private string projectFolder = "";
    private string unitTestProjectFolder = "";
    private string unitTestProjectFile = "";
    private string services = "";
    private string foundations = "";
    private string models = "";
    private string previousBranch = "";
    private string currentBranch = "";
    private string username = "";
    private string draftPullRequest = "";

    static async Task<int> Main(string[] args)
    {
        var templatePathOption = new Option<string>(
            name: "--template",
            getDefaultValue: () => @".\template.json");

        var taskNameOption = new Option<string?>(
            name: "--task",
            description: "Run only a specific task by its 'name' (exact match).");

        var dryRunOption = new Option<bool>(
            name: "--dry-run",
            description: "Show what would happen without changing files or executing commands.",
            getDefaultValue: () => false);

        var varsOption = new Option<string[]>(
            name: "-v",
            description: "Variables as key=value (repeatable). Example: -v projectFolder=C:\\Repo -v safeItemNameSingular=User",
            parseArgument: result => result.Tokens.Select(t => t.Value).ToArray());

        var root = new RootCommand("Template task runner");
        root.AddOption(templatePathOption);
        root.AddOption(taskNameOption);
        root.AddOption(dryRunOption);
        root.AddOption(varsOption);

        root.SetHandler(async (templatePath, taskName, dryRun, vars) =>
        {
            try
            {
                var runner = new TaskRunner(templatePath, BuildVariables(vars));
                await runner.RunAsync(taskName, dryRun);
            }
            catch (Exception ex)
            {
                WriteError(ex.Message);
                WriteError(ex.StackTrace ?? string.Empty);
                Environment.ExitCode = 1;
            }
        }, templatePathOption, taskNameOption, dryRunOption, varsOption);

        return await root.InvokeAsync(args);
    }

    private static Dictionary<string, string> BuildVariables(string[]? vars)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["safeItemNameSingular"] = "User",
            ["safeItemNamePlural"] = "Users",
            ["parameterSafeItemNamePluralLower"] = "users",
            ["projectFolder"] = "Stx",
            ["unitTestProjectFolder"] = "Stx.Tests.Unit",
            ["unitTestProjectFile"] = "Stx.Tests.Unit.csproj",
            ["services"] = "Services",
            ["foundations"] = "Foundations",
            ["models"] = "Models",
            ["previousBranch"] = "main",
            ["currentBranch"] = "",
            ["username"] = "",
            ["draftPullRequest"] = ""
        };

        return dict;
    }

    private static void WriteInfo(string msg) => Console.WriteLine($"[INFO] {msg}");
    private static void WriteStep(string msg) => Console.WriteLine($"  • {msg}");
    private static void WriteWarn(string msg) => Console.WriteLine($"[WARN] {msg}");
    private static void WriteError(string msg) => Console.Error.WriteLine($"[ERROR] {msg}");
}

#region Runner & Models

public sealed class TaskRunner
{
    private readonly string templatePath;
    private readonly Dictionary<string, string> vars;
    private readonly JsonSerializerOptions jsonOptions;

    public TaskRunner(string templatePath, Dictionary<string, string> vars)
    {
        this.templatePath = Path.GetFullPath(templatePath);
        this.vars = NormalizeVars(vars);
        this.jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
    }

    public async Task RunAsync(string? taskName, bool dryRun)
    {
        if (!File.Exists(templatePath))
            throw new FileNotFoundException($"template.json not found at '{templatePath}'");

        var json = await File.ReadAllTextAsync(templatePath);
        var template = JsonSerializer.Deserialize<RootTemplate>(json, jsonOptions)
                       ?? throw new InvalidOperationException("Failed to deserialize template.json");

        LogHeader(template);

        var tasks = template.Tasks ?? new();
        if (!string.IsNullOrWhiteSpace(taskName))
        {
            tasks = tasks.Where(t => string.Equals(t.Name, taskName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!tasks.Any())
                throw new InvalidOperationException($"Task '{taskName}' not found in template.json.");
        }

        foreach (var task in tasks)
        {
            Console.WriteLine();
            Console.WriteLine($"=== Task: {Sub(task.Name)} ===");
            string? currentWorkingDir = Environment.CurrentDirectory;

            // Make $currentBranch$ available per task
            vars["currentBranch"] = Sub(task.BranchName ?? string.Empty);

            foreach (var action in task.Actions ?? new())
            {
                Console.WriteLine($"\n-- Action: {Sub(action.Name)}");
                var execFolder = ResolveFolder(action.ExecutionFolder, currentWorkingDir);

                // 1) Files copy/replace
                foreach (var f in action.Files ?? Enumerable.Empty<FileMapping>())
                {
                    await HandleFileMappingAsync(f, execFolder, dryRun);
                }

                // 2) Appends (regex based)
                foreach (var ap in action.Appends ?? Enumerable.Empty<AppendStep>())
                {
                    await HandleAppendAsync(ap, execFolder, dryRun);
                }

                // 3) Executions (shell commands or cd)
                foreach (var ex in action.Executions ?? Enumerable.Empty<ExecutionStep>())
                {
                    var instruction = Sub(ex.Instruction);
                    if (IsCdInstruction(instruction, out var newDir))
                    {
                        currentWorkingDir = ResolveFolder(newDir!, execFolder);
                        Console.WriteLine($"   → cd: {currentWorkingDir}");
                        continue;
                    }

                    Console.WriteLine($"   → exec: {instruction}");
                    if (!dryRun)
                    {
                        int code = await RunShellAsync(instruction, execFolder);
                        if (code != 0)
                            throw new Exception($"Command failed (exit {code}): {instruction}");
                    }
                }
            }
        }

        // Cleanup list is just printed to console (manual)
        if (template.CleanupTasks?.Any() == true)
        {
            Console.WriteLine("\n=== Cleanup Tasks ===");
            foreach (var c in template.CleanupTasks)
                Console.WriteLine($"* {Sub(c)}");
        }

        Console.WriteLine("\nDone.");
    }

    private static string ResolveFolder(string? folder, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return fallback ?? Environment.CurrentDirectory;

        var path = folder;
        if (path.StartsWith(".\\")) path = Path.GetFullPath(path);
        if (path.StartsWith("./")) path = Path.GetFullPath(path);
        if (path.Contains("$")) { /* will be substituted later */ }

        return Path.GetFullPath(path);
    }

    private static bool IsCdInstruction(string instruction, out string? to)
    {
        // supports "cd /d \"C:\path\"" or "cd /d \"$projectFolder$\"" or plain "cd path"
        var trimmed = instruction.Trim();
        if (trimmed.StartsWith("cd ", StringComparison.OrdinalIgnoreCase))
        {
            to = trimmed[3..].Trim();
            // Strip possible '/d' on Windows
            if (to.StartsWith("/d", StringComparison.OrdinalIgnoreCase))
                to = to[2..].Trim();
            to = to.Trim('\"');
            return true;
        }

        to = null;
        return false;
    }

    private async Task HandleFileMappingAsync(FileMapping f, string workingDir, bool dryRun)
    {
        var templateFile = MakeAbsolute(Sub(f.Template), workingDir);
        var targetFile = MakeAbsolute(Sub(f.Target), workingDir);

        Console.WriteLine($"   → file: {templateFile} -> {targetFile} (replace={f.Replace})");

        if (!File.Exists(templateFile))
            throw new FileNotFoundException($"Template file not found: {templateFile}");

        string content = await File.ReadAllTextAsync(templateFile);
        content = Sub(content);

        if (!dryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);

            if (File.Exists(targetFile) && !f.Replace)
            {
                Console.WriteLine("     (exists, replace=false) skipping.");
                return;
            }

            await File.WriteAllTextAsync(targetFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private async Task HandleAppendAsync(AppendStep ap, string workingDir, bool dryRun)
    {
        var targetFile = MakeAbsolute(Sub(ap.Target), workingDir);
        Console.WriteLine($"   → append: {targetFile}");

        if (!File.Exists(targetFile))
            throw new FileNotFoundException($"Append target file not found: {targetFile}");

        string original = await File.ReadAllTextAsync(targetFile);
        string substitutedContentToAppend = Sub(ap.ContentToAppend ?? string.Empty);
        string? doesNotContain = string.IsNullOrEmpty(ap.DoesNotContainContent) ? null : Sub(ap.DoesNotContainContent);

        if (!string.IsNullOrEmpty(doesNotContain) && original.Contains(doesNotContain, StringComparison.Ordinal))
        {
            Console.WriteLine("     (doesNotContainContent present in file) skipping append.");
            return;
        }

        if (!ap.AppendEvenIfContentAlreadyExist && original.Contains(substitutedContentToAppend, StringComparison.Ordinal))
        {
            Console.WriteLine("     (content already exists) skipping append.");
            return;
        }

        string result = original;

        if (!string.IsNullOrWhiteSpace(ap.RegexToMatchForAppend))
        {
            var pattern = ap.RegexToMatchForAppend;
            var regex = new Regex(pattern, RegexOptions.Singleline);
            var match = regex.Match(original);

            if (!match.Success)
            {
                Console.WriteLine("     (regex did not match) skipping append.");
                return;
            }

            // Insert at start or end of the matched group depending on AppendToBeginning
            int insertIndex = ap.AppendToBeginning ? match.Index : match.Index + match.Length;
            result = original.Substring(0, insertIndex)
                     + substitutedContentToAppend
                     + original.Substring(insertIndex);
        }
        else
        {
            // Simple append to file start or end
            result = ap.AppendToBeginning
                ? substitutedContentToAppend + original
                : original + substitutedContentToAppend;
        }

        if (!dryRun)
        {
            await File.WriteAllTextAsync(targetFile, result, new UTF8Encoding(false));
        }
    }

    private static async Task<int> RunShellAsync(string instruction, string workingDir)
    {
        bool isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            Arguments = isWindows ? $"/c {instruction}" : $"-c \"{instruction.Replace("\"", "\\\"")}\"",
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi };
        var tcs = new TaskCompletionSource<int>();

        proc.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("     " + e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("     " + e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync();

        return proc.ExitCode;
    }

    private string Sub(string value)
    {
        // Replace tokens like $token$
        return Regex.Replace(value, "\\$(?<k>[A-Za-z0-9_]+)\\$", m =>
        {
            var key = m.Groups["k"].Value;
            if (vars.TryGetValue(key, out var v)) return v;

            // Also expose lowercase/uppercase convenience:
            if (vars.TryGetValue(key + "Lower", out var lower)) return lower;
            if (vars.TryGetValue(key + "Upper", out var upper)) return upper;

            // Fallback: return original token unchanged
            return m.Value;
        });
    }

    private static string MakeAbsolute(string path, string baseDir)
    {
        // If it's still tokenized, we can't compute a reliable absolute path; try best effort after substitution
        if (path.StartsWith(".\\") || path.StartsWith("./"))
            return Path.GetFullPath(Path.Combine(baseDir, path));

        if (Path.IsPathRooted(path)) return path;

        return Path.GetFullPath(Path.Combine(baseDir, path));
    }

    private static void LogHeader(RootTemplate t)
    {
        Console.WriteLine($"Template: {t.Name}");
        Console.WriteLine($"Desc    : {t.Description}");
        Console.WriteLine($"Org     : {t.Organisation}");
        Console.WriteLine($"Stack   : {t.Stack} | Lang: {t.Language} | Type: {t.TemplateType} | ProjectsRequired: {t.ProjectsRequired}");
    }

    private static Dictionary<string, string> NormalizeVars(Dictionary<string, string> src)
    {
        // Automatically add Upper/Lower variants (e.g., parameterSafeItemNamePluralLower)
        var dst = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in src)
        {
            dst[kv.Key] = kv.Value;
            dst[kv.Key + "Lower"] = kv.Value.ToLowerInvariant();
            dst[kv.Key + "Upper"] = kv.Value.ToUpperInvariant();
        }

        return dst;
    }
}

public sealed class RootTemplate
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("organisation")] public string Organisation { get; set; } = "";
    [JsonPropertyName("stack")] public string Stack { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "";
    [JsonPropertyName("templateType")] public string TemplateType { get; set; } = "";
    [JsonPropertyName("projectsRequired")] public string ProjectsRequired { get; set; } = "";
    [JsonPropertyName("sortOrder")] public int SortOrder { get; set; }
    [JsonPropertyName("tasks")] public List<TaskBlock>? Tasks { get; set; }
    [JsonPropertyName("cleanupTasks")] public List<string>? CleanupTasks { get; set; }
}

public sealed class TaskBlock
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("branchName")] public string? BranchName { get; set; }
    [JsonPropertyName("actions")] public List<ActionBlock>? Actions { get; set; }
}

public sealed class ActionBlock
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("executionFolder")] public string? ExecutionFolder { get; set; }

    [JsonPropertyName("files")] public List<FileMapping>? Files { get; set; }
    [JsonPropertyName("appends")] public List<AppendStep>? Appends { get; set; }
    [JsonPropertyName("executions")] public List<ExecutionStep>? Executions { get; set; }
}

public sealed class FileMapping
{
    [JsonPropertyName("template")] public string Template { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("replace")] public bool Replace { get; set; }
}

public sealed class AppendStep
{
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("doesNotContainContent")] public string? DoesNotContainContent { get; set; }
    [JsonPropertyName("regexToMatchForAppend")] public string? RegexToMatchForAppend { get; set; }
    [JsonPropertyName("contentToAppend")] public string? ContentToAppend { get; set; }
    [JsonPropertyName("appendToBeginning")] public bool AppendToBeginning { get; set; }
    [JsonPropertyName("appendEvenIfContentAlreadyExist")] public bool AppendEvenIfContentAlreadyExist { get; set; }
}

public sealed class ExecutionStep
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("instruction")] public string Instruction { get; set; } = "";
}

#endregion
