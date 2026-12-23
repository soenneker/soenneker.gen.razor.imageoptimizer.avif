using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Gen.Razor.ImageOptimizer.Avif.BuildTasks.Abstract;
using Soenneker.Libavif.Util.Abstract;
using Soenneker.Libavif.Util.Options;
using Soenneker.Libvips.Util.Abstract;
using Soenneker.Libvips.Util.Dtos;
using Soenneker.Libvips.Util.Options;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Paths.Resources.Abstract;
using Soenneker.Utils.Process.Abstract;

namespace Soenneker.Gen.Razor.ImageOptimizer.Avif.BuildTasks;

public sealed class ImageOptimizerAvifWriteRunner : IImageOptimizerAvifWriteRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
        { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private readonly ILibavifUtil _libavifUtil;
    private readonly ILibvipsUtil _libvipsUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IResourcesPathUtil _resources;
    private readonly IProcessUtil _process;

    public ImageOptimizerAvifWriteRunner(ILibavifUtil libavifUtil, ILibvipsUtil libvipsUtil,
        IDirectoryUtil directoryUtil, IFileUtil fileUtil, IResourcesPathUtil resources, IProcessUtil process)
    {
        _libavifUtil = libavifUtil ?? throw new ArgumentNullException(nameof(libavifUtil));
        _libvipsUtil = libvipsUtil ?? throw new ArgumentNullException(nameof(libvipsUtil));
        _directoryUtil = directoryUtil;
        _fileUtil = fileUtil;
        _resources = resources;
        _process = process;
    }

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        Dictionary<string, string> map = ParseArgs(args);
        if (!TryGetRequiredPath(map, "--projectDir", null, out string? projectDirectory))
            return Fail("Missing required --projectDir");

        string wwwRoot = GetFullPath(GetOptional(map, "--wwwRoot") ?? "wwwroot", projectDirectory!);
        string? outputRoot = GetOptional(map, "--outputPath");
        if (outputRoot is not null)
            outputRoot = GetFullPath(outputRoot, projectDirectory!);

        string[]? sourceExtensions = null;
        if (GetOptional(map, "--sourceExtensions") is { } configured)
        {
            sourceExtensions = ParseList(configured);
            for (int i = 0; i < sourceExtensions.Length; i++)
                sourceExtensions[i] = sourceExtensions[i].TrimStart('.');
        }

        if (!TryParseInt(GetOptional(map, "--quality"), 80, 0, 100, out int quality))
            return Fail("AVIF quality must be between 0 and 100");
        if (!TryParseInt(GetOptional(map, "--speed"), 6, 0, 10, out int speed))
            return Fail("AVIF speed must be between 0 and 10");

        bool lossless = ParseBoolean(GetOptional(map, "--lossless"), false);
        bool progressive = ParseBoolean(GetOptional(map, "--progressive"), true);
        bool stripMetadata = ParseBoolean(GetOptional(map, "--stripMetadata"), true);
        bool force = ParseBoolean(GetOptional(map, "--force"), false);
        bool warnOnSkippedWidths = ParseBoolean(GetOptional(map, "--warnOnSkippedWidths"), false);
        bool failOnError = ParseBoolean(GetOptional(map, "--failOnError"), true);
        string widthList = GetOptional(map, "--widths") ?? "480;960;1440";
        var widths = new SortedSet<int>();
        if (!widthList.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string value in ParseList(widthList))
            {
                if (!TryParseInt(value, 0, 1, 100_000, out int width))
                    return Fail("AVIF widths must be positive integers up to 100000, or 'none'");
                widths.Add(width);
            }

            if (widths.Count == 0)
                return Fail("AVIF widths must contain at least one width, or 'none'");
        }

        string cachePath = GetFullPath(GetOptional(map, "--cachePath") ?? "obj/imageoptimizer-avif/cache.json",
            projectDirectory!);

        if (!await _directoryUtil.Exists(wwwRoot, cancellationToken))
        {
            Console.WriteLine($"Soenneker.Gen.Razor.ImageOptimizer.Avif: wwwroot not found; skipping '{wwwRoot}'.");
            return 0;
        }

        var options = new AvifEncodeOptions
        {
            Quality = quality,
            Speed = speed,
            Lossless = lossless,
            Progressive = progressive,
            StripMetadata = stripMetadata
        };

        return await Optimize(wwwRoot, outputRoot, sourceExtensions, options, widths.ToArray(), cachePath, force,
            failOnError, warnOnSkippedWidths, cancellationToken);
    }

    private async ValueTask<int> Optimize(string wwwRoot, string? outputRoot,
        string[]? sourceExtensions, AvifEncodeOptions options, int[] widths,
        string cachePath, bool force, bool failOnError, bool warnOnSkippedWidths,
        CancellationToken cancellationToken)
    {
        string destinationRoot = outputRoot ?? wwwRoot;
        string[] files = await _fileUtil.GetAllFileNamesInDirectoryRecursively(wwwRoot, log: false, cancellationToken);
        string[] sources = SelectSources(files, sourceExtensions);

        // Reserve every possible output before writing anything. A source such as
        // photo-480.png must never be overwritten by a variant of photo.png.
        var sourcePaths = new HashSet<string>(sources, StringComparer.OrdinalIgnoreCase);
        var claimedOutputs = new Dictionary<string, string>(sources.Length, StringComparer.OrdinalIgnoreCase);
        foreach (string source in sources)
        {
            string output = GetOutputPath(source, wwwRoot, outputRoot);
            for (int i = -1; i < widths.Length; i++)
            {
                string path = i < 0 ? output : VariantPath(output, widths[i]);
                if (sourcePaths.Contains(path))
                    return Fail($"Refusing to overwrite source image '{path}'.");
                if (!claimedOutputs.TryAdd(path, source))
                    return Fail($"Output collision: '{source}' and '{claimedOutputs[path]}' both map to '{path}'.");
            }
        }

        Dictionary<string, AvifImageCacheEntry> previous = await ReadCache(cachePath, cancellationToken);
        IReadOnlyDictionary<string, ImageInfo>? headers = !force && previous.Count == 0 && sources.Length >= 8
            ? await ReadHeaders(sources.Concat(claimedOutputs.Keys.Where(File.Exists)), cancellationToken)
            : null;
        var cache = new Dictionary<string, AvifImageCacheEntry>(sources.Length, StringComparer.OrdinalIgnoreCase);
        int generated = 0, skipped = 0, failed = 0, cacheHits = 0;
        string settings = "|" + JsonSerializer.Serialize(options, AotJsonContext.Get<AvifEncodeOptions>()) + "|" + string.Join(",", widths) + "|" + destinationRoot +
                          "|" + typeof(ImageOptimizerAvifWriteRunner).Assembly.GetName().Version;

        // Each metadata lookup launches vipsheader. Bound concurrent processes and keep
        // forced re-encoding serial because the encoder already uses multiple threads.
        var entries = new AvifImageCacheEntry?[sources.Length];
        await Parallel.ForAsync(0, sources.Length, new ParallelOptions
        {
            MaxDegreeOfParallelism = force ? 1 : Math.Min(Environment.ProcessorCount, 6),
            CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            if (failOnError && Volatile.Read(ref failed) != 0)
                return;

            string source = sources[index];
            var digest = new byte[SHA256.HashSizeInBytes];
            token.ThrowIfCancellationRequested();
            try
            {
                await using (FileStream stream = _fileUtil.OpenRead(source))
                    await SHA256.HashDataAsync(stream, digest, token);

                if (!force && previous.TryGetValue(source, out AvifImageCacheEntry? entry) &&
                    entry.Fingerprint is { } fingerprint && MatchesFingerprint(fingerprint, digest, settings) && entry.Variants.Count > 0 &&
                    await VariantsExist(destinationRoot, entry.Variants, token))
                {
                    if (warnOnSkippedWidths)
                        WarnSkippedWidths(source, entry.Variants.Max(variant => variant.Width), widths);
                    entries[index] = entry;
                    Interlocked.Increment(ref cacheHits);
                    Interlocked.Add(ref skipped, entry.Variants.Count);
                    return;
                }

                ImageInfo sourceInfo = headers is not null && headers.TryGetValue(source, out ImageInfo info)
                    ? info : await _libvipsUtil.Identify(source, token);
                int sourceWidth = sourceInfo.Width;
                int sourceHeight = sourceInfo.Height;
                if (sourceInfo.TryGetMetadata("orientation", out string? orientation) &&
                    int.TryParse(orientation, out int value) && value is >= 5 and <= 8)
                    (sourceWidth, sourceHeight) = (sourceHeight, sourceWidth);
                if (sourceWidth <= 0 || sourceInfo.Height <= 0)
                    throw new InvalidDataException("The source image has invalid dimensions.");

                if (warnOnSkippedWidths)
                    WarnSkippedWidths(source, sourceWidth, widths);

                string output = GetOutputPath(source, wwwRoot, outputRoot);
                await _directoryUtil.Create(Path.GetDirectoryName(output)!, log: false, token);
                int smaller = Array.BinarySearch(widths, sourceWidth);
                if (smaller < 0)
                    smaller = ~smaller;

                var variants = new List<AvifImageVariant>(smaller + 1);
                // Full-size remains the unsuffixed file; equal/larger widths are not duplicated.
                for (int i = 0; i <= smaller; i++)
                {
                    int width = i == smaller ? sourceWidth : widths[i];
                    string path = width == sourceWidth ? output : VariantPath(output, width);
                    // Checked-in outputs remain authoritative even without a local cache.
                    if (!force && await _fileUtil.Exists(path, token))
                    {
                        ImageInfo existing = headers is not null && headers.TryGetValue(path, out info)
                            ? info : await _libvipsUtil.Identify(path, token);
                        variants.Add(new AvifImageVariant(RelativePath(destinationRoot, path), existing.Width, existing.Height));
                        Interlocked.Increment(ref skipped);
                        continue;
                    }

                    AvifImageVariant variant = await EncodeVariant(source, path, destinationRoot, width, sourceHeight,
                        width == sourceWidth, options, token);
                    variants.Add(variant);
                    Interlocked.Increment(ref generated);
                    Console.WriteLine(
                        $"Optimized {RelativePath(wwwRoot, source)} -> {path} ({variant.Width}x{variant.Height})");
                }

                entries[index] = new AvifImageCacheEntry(Convert.ToHexString(digest) + settings, variants);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref failed);
                await Console.Error.WriteLineAsync($"Failed to optimize '{source}' as AVIF: {exception.Message}");
            }
        });

        if (failOnError && failed != 0)
            return 1;

        // Publish cache entries in source order regardless of worker completion order.
        for (int i = 0; i < entries.Length; i++)
            if (entries[i] is { } entry)
                cache[sources[i]] = entry;
        if (sources.Length == 0 || cacheHits != sources.Length || cacheHits != previous.Count)
            await WriteJsonIfChanged(cachePath, cache, cancellationToken);
        Console.WriteLine(
            $"Soenneker.Gen.Razor.ImageOptimizer.Avif: {sources.Length} source(s), {generated} generated, {skipped} up-to-date, {failed} failed.");
        return 0;
    }

    private async Task<IReadOnlyDictionary<string, ImageInfo>> ReadHeaders(IEnumerable<string> paths, CancellationToken token)
    {
        // With multiple inputs vipsheader prefixes each metadata line with its file path.
        // A failed batch falls back to Identify so errors remain scoped to individual images.
        string relative = OperatingSystem.IsWindows() ? "win-x64/libvips/bin/vipsheader.exe" : "linux-x64/libvips/vipsheader.sh";
        string executable = await _resources.GetResourceFilePath(relative, token);
        if (OperatingSystem.IsLinux())
        {
            // NuGet extraction may remove execute permissions from the wrapper and its binary.
            foreach (string path in new[] { executable, Path.Join(Path.GetDirectoryName(executable), "bin", "vipsheader") })
            {
                UnixFileMode mode = File.GetUnixFileMode(path);
                if ((mode & UnixFileMode.UserExecute) == 0)
                    File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
            }
        }
        var headers = new ConcurrentDictionary<string, ImageInfo>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(paths.Chunk(32), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4),
            CancellationToken = token
        }, async (batch, ct) =>
        {
            if (batch.Length < 2 || batch.Any(p => p.IndexOfAny(['"', '\r', '\n']) >= 0 || p.Contains(": ", StringComparison.Ordinal)))
                return;
            string arguments = "-a \"" + string.Join("\" \"", batch) + "\"";
            if (arguments.Length > 30000) return;
            List<string> lines;
            try
            {
                lines = await _process.Start(executable, arguments: arguments, log: false, cancellationToken: ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return;
            }

            var dimensions = new Dictionary<string, ImageInfo>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                int separator = line.IndexOf(": ", StringComparison.Ordinal);
                if (separator < 0) continue;
                string path = line[..separator];
                ReadOnlySpan<char> field = line.AsSpan(separator + 2);
                dimensions.TryGetValue(path, out ImageInfo current);
                if (field.StartsWith("width: ") && int.TryParse(field[7..], out int width))
                    dimensions[path] = current with { Width = width };
                else if (field.StartsWith("height: ") && int.TryParse(field[8..], out int height))
                    dimensions[path] = current with { Height = height };
                else if (field.StartsWith("orientation: "))
                    dimensions[path] = current with { Metadata = new Dictionary<string, string> { ["orientation"] = field[13..].ToString() } };
            }
            foreach (string path in batch)
                if (dimensions.TryGetValue(path, out ImageInfo info) && info.Width > 0 && info.Height > 0)
                    headers[path] = info;
        });
        return headers;
    }

    private async ValueTask<AvifImageVariant> EncodeVariant(string source, string output, string outputRoot, int width,
        int sourceHeight, bool fullSize, AvifEncodeOptions options, CancellationToken cancellationToken)
    {
        // PNG is a lossless intermediate; libavif still handles the progressive AVIF encode.
        // Normalize EXIF orientation even for the full-size output, before stripping metadata.
        string temporaryBase =
            Path.Combine(Path.GetDirectoryName(output)!, $".{Path.GetFileName(output)}.{Guid.NewGuid()}");
        string temporaryInput = temporaryBase + ".png";
        string temporaryOutput = temporaryBase + ".avif";
        try
        {
            if (fullSize)
            {
                await _libvipsUtil.AutoRotate(source, temporaryInput, new PngOptions { StripMetadata = false },
                    cancellationToken);
            }
            else
            {
                // An explicit height bound keeps portraits constrained by width instead of a square.
                await _libvipsUtil.Resize(source, temporaryInput, width, sourceHeight,
                    options: new PngOptions { StripMetadata = false }, cancellationToken: cancellationToken);
            }

            await _libavifUtil.Encode(temporaryInput, temporaryOutput, options, cancellationToken);
            ImageInfo encoded = await _libvipsUtil.Identify(temporaryOutput, cancellationToken);
            if (encoded.Width != width || encoded.Height <= 0)
                throw new InvalidDataException($"Expected width {width}, got {encoded.Width}x{encoded.Height}.");
            // Require a native atomic rename; FileUtil.Move can fall back to copy-and-delete.
            await _fileUtil.Move(temporaryOutput, output, log: false, cancellationToken);
            return new AvifImageVariant(RelativePath(outputRoot, output), encoded.Width, encoded.Height);
        }
        finally
        {
            await _fileUtil.TryDelete(temporaryInput, log: false, CancellationToken.None);
            await _fileUtil.TryDelete(temporaryOutput, log: false, CancellationToken.None);
        }
    }

    private static bool MatchesFingerprint(string fingerprint, ReadOnlySpan<byte> digest, string settings)
    {
        const int length = SHA256.HashSizeInBytes * 2;
        if (fingerprint.Length != length + settings.Length) return false;
        Span<char> hex = stackalloc char[length];
        return Convert.TryToHexString(digest, hex, out _) && fingerprint.AsSpan(0, length).SequenceEqual(hex) &&
               fingerprint.AsSpan(length).SequenceEqual(settings);
    }

    private static void WarnSkippedWidths(string source, int sourceWidth, int[] widths)
    {
        if (widths.Length == 0 || widths[^1] <= sourceWidth)
            return;

        int first = Array.BinarySearch(widths, sourceWidth);
        first = first < 0 ? ~first : first + 1;
        Console.WriteLine(
            $"{source}: warning AVIF001: Source image is {sourceWidth}px wide; skipped requested width(s) {string.Join(", ", widths[first..])}px to avoid upscaling. Use a larger source image or reduce ImageOptimizerAvifWidths.");
    }

    private async ValueTask<bool> VariantsExist(string root, List<AvifImageVariant> variants, CancellationToken cancellationToken)
    {
        foreach (AvifImageVariant variant in variants)
        {
            if (!await _fileUtil.Exists(Path.Combine(root, variant.Path), cancellationToken))
                return false;
        }

        return true;
    }

    private static string VariantPath(string output, int width) =>
        $"{output.AsSpan(0, output.Length - ".avif".Length)}-{width}.avif";

    private static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private async Task<Dictionary<string, AvifImageCacheEntry>> ReadCache(string path,
        CancellationToken cancellationToken)
    {
        if ((await _fileUtil.Exists(path)))
        {
            try
            {
                await using FileStream stream = _fileUtil.OpenRead(path, log: false);
                var entries = await JsonSerializer.DeserializeAsync(stream,
                    AotJsonContext.Get<Dictionary<string, AvifImageCacheEntry>>(JsonOptions), cancellationToken);
                if (entries is not null)
                    return new Dictionary<string, AvifImageCacheEntry>(entries, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                /* Rebuild an obsolete or interrupted cache. */
            }
        }

        return new Dictionary<string, AvifImageCacheEntry>(StringComparer.OrdinalIgnoreCase);
    }

    private async Task WriteJsonIfChanged<T>(string path, T value, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(value, AotJsonContext.Get<T>(JsonOptions));
        if ((await _fileUtil.Exists(path)) && await _fileUtil.Read(path, cancellationToken: cancellationToken) == json)
            return;
        await _directoryUtil.Create(Path.GetDirectoryName(path)!, cancellationToken: cancellationToken);
        string temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            await _fileUtil.Write(temporary, json, cancellationToken: cancellationToken);
            // Keep cache publication atomic; do not use a copy-and-delete move fallback.
            await _fileUtil.Move(temporary, path, log: false, cancellationToken);
        }
        finally
        {
            if ((await _fileUtil.Exists(temporary)))
                await _fileUtil.Delete(temporary);
        }
    }

    private static string[] SelectSources(string[] files, string[]? sourceExtensions)
    {
        if (files.Length == 0 || sourceExtensions is { Length: 0 })
            return [];

        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = default;
        if (sourceExtensions is not null)
        {
            var extensions = new HashSet<string>(sourceExtensions.Length, StringComparer.OrdinalIgnoreCase);
            foreach (string extension in sourceExtensions)
                extensions.Add("." + extension);
            lookup = extensions.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        int[]? rented = null;
        Span<int> indices = files.Length <= 256 ? stackalloc int[files.Length] : (rented = ArrayPool<int>.Shared.Rent(files.Length));
        try
        {
            int count = 0;
            bool sorted = true;
            for (int i = 0; i < files.Length; i++)
            {
                ReadOnlySpan<char> extension = Path.GetExtension(files[i].AsSpan());
                if (sourceExtensions is null ? !IsDefaultExtension(extension) : !lookup.Contains(extension))
                    continue;

                if (sorted && count != 0 && StringComparer.OrdinalIgnoreCase.Compare(files[indices[count - 1]], files[i]) > 0)
                    sorted = false;
                indices[count++] = i;
            }

            if (count == 0)
                return [];
            if (sorted && count == files.Length)
                return files;
            if (!sorted)
                SortIndices(indices[..count], files);

            var sources = new string[count];
            for (int i = 0; i < count; i++)
                sources[i] = files[indices[i]];
            return sources;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static bool IsDefaultExtension(ReadOnlySpan<char> extension) =>
        extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    private static void SortIndices(Span<int> indices, string[] files)
    {
        // Break case-insensitive ties by input position to preserve stable ordering.
        indices.Sort((left, right) =>
        {
            int order = StringComparer.OrdinalIgnoreCase.Compare(files[left], files[right]);
            return order != 0 ? order : left.CompareTo(right);
        });
    }

    private static string GetOutputPath(string source, string wwwRoot, string? outputRoot)
    {
        if (outputRoot is null)
            return Path.ChangeExtension(source, ".avif");

        return Path.Combine(outputRoot, Path.ChangeExtension(Path.GetRelativePath(wwwRoot, source), ".avif"));
    }

    private static bool TryGetRequiredPath(IReadOnlyDictionary<string, string> map, string key, string? basePath,
        out string? path)
    {
        path = GetOptional(map, key);
        if (path is null)
            return false;
        path = GetFullPath(path, basePath ?? Environment.CurrentDirectory);
        return true;
    }

    private static string GetFullPath(string path, string basePath)
    {
        path = path.Trim().Trim('"');
        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(basePath, path));
    }

    private static string[] ParseList(string value) => value.Split([';', ','],
                                                                StringSplitOptions.RemoveEmptyEntries |
                                                                StringSplitOptions.TrimEntries)
                                                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool TryParseInt(string? value, int defaultValue, int minimum, int maximum, out int result)
    {
        result = defaultValue;
        if (!string.IsNullOrWhiteSpace(value) && !int.TryParse(value.Trim().Trim('"'), out result))
            return false;
        return result >= minimum && result <= maximum;
    }

    private static bool ParseBoolean(string? value, bool defaultValue) => string.IsNullOrWhiteSpace(value)
        ?
        defaultValue
        : bool.TryParse(value.Trim().Trim('"'), out bool result)
            ? result
            : defaultValue;

    private static string? GetOptional(IReadOnlyDictionary<string, string> map, string key) =>
        map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim().Trim('"') : null;

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(args.Length / 2, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index].StartsWith("--", StringComparison.Ordinal) && index + 1 < args.Length)
                map[args[index]] = args[++index];
        }

        return map;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"Soenneker.Gen.Razor.ImageOptimizer.Avif: {message}");
        return 1;
    }
}
