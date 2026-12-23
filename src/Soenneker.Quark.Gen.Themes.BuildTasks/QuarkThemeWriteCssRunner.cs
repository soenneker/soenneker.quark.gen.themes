using Soenneker.Extensions.Task;
using Soenneker.Css.Minify.Abstract;
using Soenneker.Extensions.ValueTask;
using Soenneker.Quark.Gen.Themes.BuildTasks.Abstract;
using Soenneker.Quark.Gen.Themes.BuildTasks.Dtos;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Buffers;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using Soenneker.Extensions.String;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Soenneker.Quark.Gen.Themes.BuildTasks;

/// <inheritdoc cref="IQuarkThemeWriteCssRunner" />
public class QuarkThemeWriteCssRunner : IQuarkThemeWriteCssRunner
{
    private const string _manifestTypeName = "Soenneker.Quark.Gen.Themes.Generated.QuarkThemeCssManifest";
    private const string _manifestFieldName = "Data";

    private readonly ICssMinifier _cssMinifier;
    private readonly ILogger<QuarkThemeWriteCssRunner> _logger;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IServiceProvider _services;

    public QuarkThemeWriteCssRunner(ICssMinifier cssMinifier, ILogger<QuarkThemeWriteCssRunner> logger, IFileUtil fileUtil,
        IDirectoryUtil directoryUtil, IServiceProvider services)
    {
        _cssMinifier = cssMinifier;
        _logger = logger;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _services = services;
    }

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            Dictionary<string, string> map = ParseArgs(args);

            if (!map.TryGetValue("--targetPath", out string? targetPath) || string.IsNullOrWhiteSpace(targetPath))
                return Fail("Missing required --targetPath");

            if (!map.TryGetValue("--projectDir", out string? projectDir) || string.IsNullOrWhiteSpace(projectDir))
                return Fail("Missing required --projectDir");

            bool buildUnminified = ParseBool(map, "--buildUnminified", defaultValue: true);
            bool buildMinified = ParseBool(map, "--buildMinified", defaultValue: true);
            bool buildTailwind = ParseBool(map, "--buildTailwind", defaultValue: true);

            // When Windows cmd escapes the closing quote on projectDir, the rest of the args are swallowed
            // so --buildMinified may be missing from the map; we default to true, but log to diagnose.
            if (!map.ContainsKey("--buildUnminified") || !map.ContainsKey("--buildMinified") || !map.ContainsKey("--buildTailwind"))
                _logger.LogWarning(
                    "buildUnminified={BuildUnminified} buildMinified={BuildMinified} buildTailwind={BuildTailwind} (some args may have been swallowed by shell quoting)",
                    buildUnminified,
                    buildMinified,
                    buildTailwind);

            targetPath = SanitizePathArg(targetPath);
            projectDir = SanitizePathArg(projectDir);
            targetPath = Path.GetFullPath(targetPath);
            projectDir = Path.GetFullPath(projectDir);

            _logger.LogInformation("Starting theme CSS generation for project {ProjectDir}.", projectDir);
            _logger.LogInformation(
                "Theme CSS generation target assembly: {TargetPath} (buildUnminified={BuildUnminified}, buildMinified={BuildMinified}, buildTailwind={BuildTailwind}).",
                targetPath,
                buildUnminified,
                buildMinified,
                buildTailwind);

            if (!await _fileUtil.Exists(targetPath, cancellationToken).NoSync())
                return Fail($"Target assembly not found: {targetPath}");

            string targetDir = Path.GetDirectoryName(targetPath) ?? projectDir;

            _logger.LogInformation("Loading target assembly from {TargetDir}.", targetDir);
            var loadContext = new ProbingLoadContext(targetDir);
            Assembly asm = loadContext.LoadFromAssemblyPath(targetPath);

            _logger.LogInformation("Reading embedded theme manifest...");
            string? manifest = ReadManifest(asm);

            if (manifest.IsNullOrWhiteSpace())
            {
                _logger.LogInformation("No theme manifest entries were found. Nothing to generate.");
                return 0; // nothing to do
            }

            // Probe Quark assemblies first. Custom deployments may provide generators in other references.
            AssemblyName[] references = asm.GetReferencedAssemblies();
            await LoadReferencedAssemblies(loadContext, targetDir, references, true, cancellationToken).NoSync();
            Type? componentsGen = FindLoadedType(loadContext, "Soenneker.Quark.ComponentsCssGenerator");
            Type? tailwindGen = buildTailwind ? FindLoadedType(loadContext, "Soenneker.Quark.ThemeTailwindCssGenerator") : null;
            if (componentsGen is null || (buildTailwind && tailwindGen is null))
            {
                await LoadReferencedAssemblies(loadContext, targetDir, references, false, cancellationToken).NoSync();
                componentsGen ??= FindLoadedType(loadContext, "Soenneker.Quark.ComponentsCssGenerator");
                if (buildTailwind)
                    tailwindGen ??= FindLoadedType(loadContext, "Soenneker.Quark.ThemeTailwindCssGenerator");
            }
            if (componentsGen is null)
                return Fail("Missing required type: Soenneker.Quark.ComponentsCssGenerator");

            if (buildTailwind && tailwindGen is null)
                _logger.LogWarning("Missing type Soenneker.Quark.ThemeTailwindCssGenerator. Tailwind token CSS generation will be skipped.");

            List<ManifestEntry> entries = ParseManifest(manifest);
            _logger.LogInformation("Processing {EntryCount} theme manifest entries.", entries.Count);

            foreach (ManifestEntry entry in entries)
            {
                Type? themeType = asm.GetType(entry.ThemeTypeName, throwOnError: false, ignoreCase: false);
                if (themeType is null)
                {
                    _logger.LogWarning("Skipping theme entry because type {ThemeTypeName} could not be found.", entry.ThemeTypeName);
                    continue;
                }

                MemberInfo? factory = FindSingleThemeFactory(themeType);
                if (factory is null)
                {
                    _logger.LogWarning("Skipping theme entry {ThemeTypeName} because no unique theme factory was found.", entry.ThemeTypeName);
                    continue;
                }

                object? themeInstance = factory switch
                {
                    PropertyInfo p => p.GetValue(null),
                    MethodInfo m => InvokeThemeFactory(m, _services),
                    _ => null
                };

                if (themeInstance is null)
                {
                    _logger.LogWarning("Skipping theme entry {ThemeTypeName} because the factory returned null.", entry.ThemeTypeName);
                    continue;
                }

                string? componentCss = buildUnminified || buildMinified ? GenerateCss(themeInstance, componentsGen) : null;
                if (componentCss is null)
                {
                    _logger.LogInformation("Component CSS generation returned no content for {ThemeTypeName}.", entry.ThemeTypeName);
                }
                else
                {
                    string outputPath = entry.OutputPath;
                    if (!Path.IsPathRooted(outputPath))
                        outputPath = Path.GetFullPath(Path.Combine(projectDir, outputPath));

                    // Two files: base.css (unminified) and base.min.css (minified). Write each only when its flag is true.
                    string unminifiedPath = GetBaseCssPath(outputPath);

                    if (buildUnminified)
                    {
                        _logger.LogInformation("Writing unminified theme CSS for {ThemeTypeName} to {OutputPath}.", entry.ThemeTypeName, unminifiedPath);
                        await AtomicWriteUtf8NoBom(unminifiedPath, componentCss, cancellationToken).NoSync();
                    }

                    if (buildMinified)
                    {
                        string minifiedPath = GetMinifiedPath(unminifiedPath);
                        _logger.LogInformation("Writing minified theme CSS for {ThemeTypeName} to {OutputPath}.", entry.ThemeTypeName, minifiedPath);
                        string minifiedCss = await _cssMinifier.Minify(componentCss, cancellationToken).NoSync();
                        await AtomicWriteUtf8NoBom(minifiedPath, minifiedCss, cancellationToken).NoSync();
                    }
                }

                if (buildTailwind && entry.BuildTailwind && tailwindGen is not null)
                {
                    string? tailwindCss = GenerateCss(themeInstance, tailwindGen);
                    if (tailwindCss is null)
                    {
                        _logger.LogInformation("Tailwind token CSS generation returned no content for {ThemeTypeName}.", entry.ThemeTypeName);
                        continue;
                    }

                    string tailwindOutputPath = entry.TailwindOutputPath;
                    if (!Path.IsPathRooted(tailwindOutputPath))
                        tailwindOutputPath = Path.GetFullPath(Path.Combine(projectDir, tailwindOutputPath));

                    _logger.LogInformation("Writing Tailwind token CSS for {ThemeTypeName} to {OutputPath}.", entry.ThemeTypeName, tailwindOutputPath);
                    await AtomicWriteUtf8NoBom(tailwindOutputPath, tailwindCss, cancellationToken).NoSync();
                }
            }

            _logger.LogInformation("Completed theme CSS generation for project {ProjectDir}.", projectDir);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    /// <summary>
    /// Strips garbage from path args when Windows cmd escapes the closing quote (e.g. projectDir becomes "...Demo\" --buildUnminified...").
    /// </summary>
    private static string SanitizePathArg(string value)
    {
        value = value.Trim();
        int quoteIdx = value.IndexOf('"');
        if (quoteIdx >= 0)
            value = value.Substring(0, quoteIdx);
        return value.Trim()
                    .Trim('"', '\\', ' ');
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (string.IsNullOrWhiteSpace(key) || key[0] != '-')
                continue;

            if (i + 1 >= args.Length)
                break;

            string value = args[i + 1];
            if (string.IsNullOrWhiteSpace(value) || value[0] == '-')
                continue;

            map[key] = value;
            i++;
        }

        return map;
    }

    private static bool ParseBool(IReadOnlyDictionary<string, string> map, string key, bool defaultValue)
    {
        if (!map.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value))
            return defaultValue;

        value = value.Trim();
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1")
            return true;
        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) || value == "0")
            return false;

        return defaultValue;
    }

    /// <summary>
    /// Normalizes the path so it ends with .css (not .min.css). If manifest path is theme.min.css, returns theme.css.
    /// </summary>
    private static string GetBaseCssPath(string outputPath)
    {
        string dir = Path.GetDirectoryName(outputPath) ?? ".";
        string fileName = Path.GetFileName(outputPath);
        if (fileName.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase))
            fileName = string.Concat(fileName.AsSpan(0, fileName.Length - 7), ".css"); // .min.css -> .css
        return Path.Combine(dir, fileName);
    }

    /// <summary>
    /// Returns the path for the minified file: base.css -> base.min.css.
    /// </summary>
    private static string GetMinifiedPath(string baseCssPath)
    {
        string dir = Path.GetDirectoryName(baseCssPath) ?? ".";
        string fileName = Path.GetFileName(baseCssPath);
        int lastDot = fileName.LastIndexOf('.');
        if (lastDot <= 0)
            return Path.Combine(dir, fileName + ".min");
        return Path.Combine(dir, fileName.Insert(lastDot, ".min"));
    }

    private static string? ReadManifest(Assembly asm)
    {
        Type? type = asm.GetType(_manifestTypeName, throwOnError: false, ignoreCase: false);
        if (type is null)
            return null;

        // const string Data => emits as a literal field
        FieldInfo? field = type.GetField(_manifestFieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (field?.FieldType == typeof(string))
            return field.GetRawConstantValue() as string;

        return null;
    }

    private async ValueTask LoadReferencedAssemblies(ProbingLoadContext context, string targetDir, IEnumerable<AssemblyName> refs, bool quarkOnly,
        CancellationToken cancellationToken)
    {
        string frameworkDir = Path.Combine(targetDir, "wwwroot", "_framework");

        foreach (AssemblyName refName in refs)
        {
            string? name = refName.Name;
            if (name.IsNullOrWhiteSpace() || name.StartsWith("Soenneker.Quark", StringComparison.OrdinalIgnoreCase) != quarkOnly)
                continue;

            string candidate = Path.Combine(targetDir, name + ".dll");

            if (await _fileUtil.Exists(candidate, cancellationToken)
                               .NoSync())
            {
                try
                {
                    context.LoadFromAssemblyPath(candidate);
                }
                catch
                {
                    /* ignore */
                }

                continue;
            }

            candidate = Path.Combine(frameworkDir, name + ".dll");

            if (await _fileUtil.Exists(candidate, cancellationToken)
                               .NoSync())
            {
                try
                {
                    context.LoadFromAssemblyPath(candidate);
                }
                catch
                {
                    /* ignore */
                }
            }
        }
    }

    private static Type? FindLoadedType(AssemblyLoadContext context, string fullName)
    {
        foreach (Assembly a in context.Assemblies)
        {
            try
            {
                Type? t = a.GetType(fullName, throwOnError: false, ignoreCase: false);
                if (t is not null)
                    return t;
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

    private static MemberInfo? FindSingleThemeFactory(Type themeClass)
    {
        MemberInfo? match = null;

        foreach (PropertyInfo prop in themeClass.GetProperties(BindingFlags.Public | BindingFlags.Static))
        {
            if (prop.GetMethod is null)
                continue;

            if (!IsThemeType(prop.PropertyType))
                continue;

            if (match is not null)
                return null;

            match = prop;
        }

        foreach (MethodInfo method in themeClass.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (!IsThemeFactoryMethod(method))
                continue;

            if (!IsThemeType(method.ReturnType))
                continue;

            if (match is not null)
                return null;

            match = method;
        }

        return match;
    }

    private static bool IsThemeType(Type t) =>
        string.Equals(t.FullName, "Soenneker.Quark.Theme", StringComparison.Ordinal);

    private static bool IsThemeFactoryMethod(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length == 0)
            return true;

        if (parameters.Length != 1)
            return false;

        return typeof(IServiceProvider).IsAssignableFrom(parameters[0].ParameterType);
    }

    private static object? InvokeThemeFactory(MethodInfo method, IServiceProvider services)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length == 0)
            return method.Invoke(null, null);

        if (parameters.Length == 1 && typeof(IServiceProvider).IsAssignableFrom(parameters[0].ParameterType))
            return method.Invoke(null, new object?[] { services });

        return null;
    }

    private static string? GenerateCss(object themeInstance, Type componentsGeneratorType)
    {
        Type themeType = themeInstance.GetType();
        MethodInfo? componentsMethod = FindSingleArgMethod(componentsGeneratorType, "Generate", themeType);
        if (componentsMethod is null)
            return null;

        var css = componentsMethod.Invoke(null, new[] { themeInstance }) as string;
        return string.IsNullOrWhiteSpace(css) ? null : css;
    }

    private static MethodInfo? FindSingleArgMethod(Type type, string name, Type argType)
    {
        foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (!string.Equals(m.Name, name, StringComparison.Ordinal))
                continue;

            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length != 1)
                continue;

            if (ps[0]
                .ParameterType.IsAssignableFrom(argType))
                return m;
        }

        return null;
    }


    private static List<ManifestEntry> ParseManifest(string data)
    {
        var entries = new List<ManifestEntry>();
        ReadOnlySpan<char> text = data;
        foreach (Range line in text.SplitAny("\r\n"))
            if (TryParseManifestLine(text[line], out ManifestEntry entry))
                entries.Add(entry);
        return entries;
    }

    private static bool TryParseManifestLine(ReadOnlySpan<char> line, out ManifestEntry entry)
    {
        entry = default;
        Span<Range> fields = stackalloc Range[6];
        int count = line.Split(fields, '|', StringSplitOptions.TrimEntries);
        if (count < 2 || line[fields[0]].IsEmpty || line[fields[1]].IsEmpty)
            return false;

        // Legacy manifests only specify build flags when both columns are present.
        bool unminified = count < 4 || ParseManifestBool(line[fields[2]]);
        bool minified = count < 4 || ParseManifestBool(line[fields[3]]);
        string tailwindPath = count >= 5 && !line[fields[4]].IsEmpty
            ? line[fields[4]].ToString()
            : "tailwind/quark-theme.generated.css";
        bool tailwind = count < 6 || ParseManifestBool(line[fields[5]]);
        entry = new ManifestEntry(line[fields[0]].ToString(), line[fields[1]].ToString(), unminified, minified, tailwindPath, tailwind);
        return true;
    }

    private static bool ParseManifestBool(ReadOnlySpan<char> value) =>
        !value.SequenceEqual("0") && !value.Equals("false", StringComparison.OrdinalIgnoreCase);

    private async ValueTask AtomicWriteUtf8NoBom(string path, string content, CancellationToken cancellationToken)
    {
        string? dir = Path.GetDirectoryName(path);

        if (dir.IsNullOrWhiteSpace())
        {
            dir = _directoryUtil.GetWorkingDirectory();
        }

        await _directoryUtil.Create(dir, true, cancellationToken)
                            .NoSync();

        if (await _fileUtil.Exists(path, cancellationToken).NoSync() && await Matches(path, content, cancellationToken).NoSync())
            return;

        await _fileUtil.WriteAtomically(path, content, log: false, cancellationToken).NoSync();
    }

    private async ValueTask<bool> Matches(string path, string content, CancellationToken token)
    {
        using var reader = new StreamReader(_fileUtil.OpenRead(path, log: false));
        char[] buffer = ArrayPool<char>.Shared.Rent(8192);
        try
        {
            int offset = 0;
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token).NoSync()) > 0)
            {
                if (count > content.Length - offset || !content.AsSpan(offset, count).SequenceEqual(buffer.AsSpan(0, count)))
                    return false;
                offset += count;
            }
            return offset == content.Length;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
