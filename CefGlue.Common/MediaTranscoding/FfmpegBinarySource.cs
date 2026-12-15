#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>
/// Locates an FFmpeg binary on disk, in the system PATH, in an embedded resource or in any stream (e.g. Avalonia assets).
/// </summary>
public static class FfmpegBinarySource
{
    private static readonly string FileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    public static IFfmpegExecutableProvider FromFilePath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return new PathProvider(() => Path.GetFullPath(filePath));
    }

    public static IFfmpegExecutableProvider FromSystemPath() => new PathProvider(() =>
        Environment.GetEnvironmentVariable("PATH")?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory, FileName))
            .FirstOrDefault(File.Exists));

    public static IFfmpegExecutableProvider Chain(params IFfmpegExecutableProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        return new PathProvider(() => providers.Select(Find).FirstOrDefault(path => path != null));
    }

    public static IFfmpegExecutableProvider FromEmbeddedResource(
        Assembly assembly,
        string resourceName,
        string? extractionDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        var name = assembly.GetName();
        return new StreamProvider(() => assembly.GetManifestResourceStream(resourceName),
            $"{name.Name}_{name.Version}_{resourceName}", extractionDirectory);
    }

    public static IFfmpegExecutableProvider FromStream(
        Func<Stream> streamFactory,
        string cacheKey,
        string? extractionDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(streamFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        return new StreamProvider(streamFactory, cacheKey, extractionDirectory);
    }

    /// <summary>Returns an existing file, or null. Providers may be supplied by the application.</summary>
    internal static string? Find(IFfmpegExecutableProvider? provider)
    {
        var path = provider?.ResolveExecutablePath();
        return File.Exists(path) ? path : null;
    }

    private sealed class PathProvider(Func<string?> resolve) : IFfmpegExecutableProvider
    {
        public string? ResolveExecutablePath()
        {
            var path = resolve();
            return File.Exists(path) ? path : null;
        }
    }

    private sealed class StreamProvider(Func<Stream?> open, string cacheKey, string? directory) : IFfmpegExecutableProvider
    {
        private readonly object _lock = new();
        private string? _path;

        public string? ResolveExecutablePath()
        {
            lock (_lock)
            {
                if (File.Exists(_path)) return _path;
                using var source = open();
                if (source == null) return null;

                var folder = string.IsNullOrWhiteSpace(directory)
                    ? Path.Combine(Path.GetTempPath(), "CefGlue", "ffmpeg", SafeName(cacheKey)) : directory;
                var target = Path.Combine(folder, FileName);
                if (source.CanSeek && File.Exists(target) && new FileInfo(target).Length == source.Length)
                {
                    MakeExecutable(target);
                    return _path = target;
                }

                Directory.CreateDirectory(folder);
                // Publish atomically. Another process may extract or run the same cached file.
                var temporary = Path.Combine(folder, $"{FileName}.{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var file = File.Create(temporary)) source.CopyTo(file);
                    MakeExecutable(temporary);
                    File.Move(temporary, target, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Use an existing copy. */ }
                finally { File.Delete(temporary); }
                return _path = File.Exists(target) ? target : null;
            }
        }

        private static void MakeExecutable(string path)
        {
            if (OperatingSystem.IsWindows()) return;
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            var mode = File.GetUnixFileMode(path);
            if ((mode & execute) != execute) File.SetUnixFileMode(path, mode | execute);
        }

        private static string SafeName(string key)
        {
            var readable = string.Concat(key.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').Take(24));
            return $"{readable}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 8))}";
        }
    }
}
