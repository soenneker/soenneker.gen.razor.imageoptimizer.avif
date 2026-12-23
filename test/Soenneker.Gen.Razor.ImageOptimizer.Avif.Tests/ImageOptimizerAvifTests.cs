using Soenneker.Utils.Path;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.MemoryStream;
using Microsoft.Extensions.Logging.Abstractions;
using Soenneker.Utils.File.Abstract;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Soenneker.Gen.Razor.ImageOptimizer.Avif.BuildTasks;
using Soenneker.Gen.Razor.ImageOptimizer.Avif.BuildTasks.Abstract;
using Soenneker.Libvips.Util.Abstract;

namespace Soenneker.Gen.Razor.ImageOptimizer.Avif.Tests;

public sealed class ImageOptimizerAvifTests
{
    private static readonly IDirectoryUtil _directories = new Soenneker.Utils.Directory.DirectoryUtil(new PathUtil(), NullLogger<Soenneker.Utils.Directory.DirectoryUtil>.Instance);

    private static readonly IFileUtil _files = new Soenneker.Utils.File.FileUtil(NullLogger<Soenneker.Utils.File.FileUtil>.Instance, new MemoryStreamUtil());

    [Test]
    public async ValueTask Parallel_sources_preserve_cache_order_and_retry_failed_images(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Startup.ConfigureServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IImageOptimizerAvifWriteRunner>();
        var vips = provider.GetRequiredService<ILibvipsUtil>();
        string root = CreateRoot();
        try
        {
            string images = Path.Combine(root, "wwwroot");
            string source = Path.Combine(images, "first.png");
            await vips.Run($"black \"{source}\" 32 16 --bands 3", log: false, cancellationToken: cancellationToken);
            for (int i = 0; i < 6; i++)
                File.Copy(source, Path.Combine(images, $"copy {i}.png"));
            string broken = Path.Combine(images, "broken.png");
            await _files.Write(broken, "invalid image", cancellationToken: cancellationToken);
            string[] args = ["--projectDir", root, "--speed", "10"];
            (await runner.Run([..args, "--failOnError", "false"], cancellationToken)).Should().Be(0);
            Directory.GetFiles(images, "*.avif").Should().HaveCount(7);
            string cache = Path.Combine(root, "obj", "imageoptimizer-avif", "cache.json");
            string partial = await _files.Read(cache, cancellationToken: cancellationToken);
            partial.Should().NotContain("broken.png");
            (await runner.Run(args, cancellationToken)).Should().Be(1);
            (await _files.Read(cache, cancellationToken: cancellationToken)).Should().Be(partial);

            File.Copy(source, broken, overwrite: true);
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            Directory.GetFiles(images, "*.avif").Should().HaveCount(8);
            string complete = await _files.Read(cache, cancellationToken: cancellationToken);
            await _files.Delete(cache, cancellationToken: cancellationToken);
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            (await _files.Read(cache, cancellationToken: cancellationToken)).Should().Be(complete);
        }
        finally { DeleteRoot(root); }
    }

    [Test]
    public async ValueTask Preserves_existing_variants_without_cache_and_regenerates_only_when_forced(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Startup.ConfigureServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        ILibvipsUtil vips = provider.GetRequiredService<ILibvipsUtil>();
        IImageOptimizerAvifWriteRunner runner = provider.GetRequiredService<IImageOptimizerAvifWriteRunner>();
        string root = CreateRoot();
        try
        {
            string images = Path.Combine(root, "wwwroot", "image folder");
            await _directories.Create(images, cancellationToken: cancellationToken);
            string source = Path.Combine(images, "sample.png");
            await vips.Run($"black \"{source}\" 1000 500 --bands 4", log: false, cancellationToken: cancellationToken);
            string[] args = ["--projectDir", root, "--widths", "1440;480;240;480;960", "--speed", "10", "--quality", "60"];
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            foreach (int width in new[] { 240, 480, 960, 1000 })
            {
                string file = Path.Combine(images, width == 1000 ? "sample.avif" : $"sample-{width}.avif");
                var actual = await vips.Identify(file, cancellationToken: cancellationToken);
                actual.Width.Should().Be(width);
                actual.Height.Should().Be(width / 2);
            }
            Directory.GetFiles(Path.Combine(root, "wwwroot"), "*.json", SearchOption.AllDirectories).Should().BeEmpty();
            (await provider.GetRequiredService<IFileUtil>().Exists(Path.Combine(images, "sample-1440.avif"), cancellationToken: cancellationToken)).Should().BeFalse();
            string output = Path.Combine(images, "sample-480.avif");
            DateTime original = (await provider.GetRequiredService<IFileUtil>().GetLastModified(output, cancellationToken: cancellationToken))!.Value.UtcDateTime;
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            (await provider.GetRequiredService<IFileUtil>().GetLastModified(output, cancellationToken: cancellationToken))!.Value.UtcDateTime.Should().Be(original);

            // A fresh checkout has outputs but no cache; changing settings must still preserve them.
            await _files.Delete(Path.Combine(root, "obj", "imageoptimizer-avif", "cache.json"), cancellationToken: cancellationToken);
            args[^1] = "65";
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            (await provider.GetRequiredService<IFileUtil>().GetLastModified(output, cancellationToken: cancellationToken))!.Value.UtcDateTime.Should().Be(original);
            string fullOutput = Path.Combine(images, "sample.avif");
            DateTime fullTime = File.GetLastWriteTimeUtc(fullOutput);
            await provider.GetRequiredService<IFileUtil>().Delete(output, cancellationToken: cancellationToken);
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            (await provider.GetRequiredService<IFileUtil>().Exists(output, cancellationToken: cancellationToken)).Should().BeTrue();

            File.GetLastWriteTimeUtc(fullOutput).Should().Be(fullTime);

            // Source changes also preserve existing outputs until explicitly forced.
            DateTime sourceTime = (await provider.GetRequiredService<IFileUtil>().GetLastModified(source, cancellationToken: cancellationToken))!.Value.UtcDateTime;
            await vips.Run($"black \"{source}\" 800 400 --bands 4", log: false, cancellationToken: cancellationToken);
            await provider.GetRequiredService<IFileUtil>().SetLastWriteTimeUtc(source, sourceTime, cancellationToken: cancellationToken);
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            File.GetLastWriteTimeUtc(fullOutput).Should().Be(fullTime);
            (await vips.Identify(fullOutput, cancellationToken: cancellationToken)).Width.Should().Be(1000);
            (await runner.Run([..args, "--force", "true"], cancellationToken)).Should().Be(0);
            var smaller = await vips.Identify(fullOutput, cancellationToken: cancellationToken);
            smaller.Width.Should().Be(800);
            smaller.Height.Should().Be(400);

            foreach (string variant in Directory.GetFiles(images, "sample-*.avif"))
                await provider.GetRequiredService<IFileUtil>().Delete(variant, cancellationToken: cancellationToken);
            (await runner.Run(["--projectDir", root, "--widths", "none", "--speed", "10"], cancellationToken)).Should().Be(0);
            Directory.GetFiles(images, "*.avif").Should().ContainSingle().Which.Should().Be(Path.Combine(images, "sample.avif"));
            Directory.GetFiles(images, ".*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally { DeleteRoot(root); }
    }

    [Test]
    [Arguments(32, 16)]
    [Arguments(32, 64)]
    [Arguments(480, 960)]
    public async ValueTask Small_images_and_separate_output_roots_generate_only_images(int width, int height, CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Startup.ConfigureServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var vips = provider.GetRequiredService<ILibvipsUtil>();
        var runner = provider.GetRequiredService<IImageOptimizerAvifWriteRunner>();
        string root = CreateRoot();
        try
        {
            string image = Path.Combine(root, "wwwroot", "tiny.png");
            await vips.Run($"black \"{image}\" {width} {height} --bands 3", log: false, cancellationToken: cancellationToken);
            string[] args = ["--projectDir", root, "--outputPath", "generated", "--speed", "10"];
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            (await runner.Run(args, cancellationToken)).Should().Be(0);
            TestContext.Current!.Output.GetStandardOutput().Should().NotContain("warning AVIF001");
            (await runner.Run([..args, "--warnOnSkippedWidths", "true"], cancellationToken)).Should().Be(0);
            TestContext.Current!.Output.GetStandardOutput().Should().Contain("warning AVIF001");
            var actual = await vips.Identify(Path.Combine(root, "generated", "tiny.avif"), cancellationToken: cancellationToken);
            actual.Width.Should().Be(width);
            actual.Height.Should().Be(height);
            Directory.GetFiles(Path.Combine(root, "generated"), "*.json").Should().BeEmpty();
            Directory.GetFiles(Path.Combine(root, "generated"), "*.avif").Should().HaveCount(1);
            Directory.GetFiles(Path.Combine(root, "wwwroot"), "*.avif").Should().BeEmpty();
        }
        finally { DeleteRoot(root); }
    }

    [Test]
    public async ValueTask Portrait_variants_use_requested_width_and_preserve_aspect_ratio(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Startup.ConfigureServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var vips = provider.GetRequiredService<ILibvipsUtil>();
        var runner = provider.GetRequiredService<IImageOptimizerAvifWriteRunner>();
        string root = CreateRoot();
        try
        {
            string image = Path.Combine(root, "wwwroot", "portrait.png");
            await vips.Run($"black \"{image}\" 600 1200 --bands 3", log: false, cancellationToken: cancellationToken);
            (await runner.Run(["--projectDir", root, "--speed", "10"], cancellationToken)).Should().Be(0);
            var resized = await vips.Identify(Path.Combine(root, "wwwroot", "portrait-480.avif"), cancellationToken: cancellationToken);
            resized.Width.Should().Be(480);
            resized.Height.Should().Be(960);
            var full = await vips.Identify(Path.Combine(root, "wwwroot", "portrait.avif"), cancellationToken: cancellationToken);
            full.Width.Should().Be(600);
            full.Height.Should().Be(1200);
            Directory.GetFiles(Path.Combine(root, "wwwroot"), "*.avif").Should().HaveCount(2);
        }
        finally { DeleteRoot(root); }
    }

    [Test]
    public async ValueTask Invalid_widths_and_output_collisions_fail_before_writing(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Startup.ConfigureServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IImageOptimizerAvifWriteRunner>();
        string root = CreateRoot();
        try
        {
            foreach (string widths in new[] { "0", "-1", "480;abc", ";", "100001" })
                (await runner.Run(["--projectDir", root, "--widths", widths], cancellationToken)).Should().Be(1);
            await provider.GetRequiredService<IFileUtil>().Write(Path.Combine(root, "wwwroot", "photo.png"), "not decoded", cancellationToken: cancellationToken);
            await provider.GetRequiredService<IFileUtil>().Write(Path.Combine(root, "wwwroot", "photo-480.png"), "not decoded", cancellationToken: cancellationToken);
            (await runner.Run(["--projectDir", root], cancellationToken)).Should().Be(1);
            Directory.GetFiles(Path.Combine(root, "wwwroot"), "*.avif").Should().BeEmpty();
        }
        finally { DeleteRoot(root); }
    }

    private static string CreateRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "avif-generator-tests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(root, "wwwroot"));
        return root;
    }

    private static void DeleteRoot(string root)
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "avif-generator-tests")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected test directory.");
        Directory.Delete(root, recursive: true);
    }
}
