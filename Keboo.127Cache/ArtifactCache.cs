using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Keboo.LocalCache;

public sealed class ArtifactCache
{
    private static readonly Dictionary<string, PublicationGate> PublicationGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly IOptions<ProxyOptions> _options;
    private readonly IBuildSource _source;
    private readonly ILogger _logger;
    private readonly ArtifactIntegrityStore _integrity;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<long, byte> _warned = new();

    public ArtifactCache(IOptions<ProxyOptions> options, IGitHubClient github)
        : this(options, new GitHubActionsBuildSource(options.Value, github), NullLogger.Instance)
    {
    }

    public ArtifactCache(IOptions<ProxyOptions> options, IGitHubClient github, ILogger<ArtifactCache> logger)
        : this(options, new GitHubActionsBuildSource(options.Value, github), logger)
    {
    }

    public ArtifactCache(IOptions<ProxyOptions> options, IBuildSource source, ILogger? logger = null)
    {
        _options = options;
        _source = source;
        _logger = logger ?? NullLogger.Instance;
        _integrity = new ArtifactIntegrityStore(_logger);
    }

    internal ArtifactCache CreateIndependent() => new(_options, _source, _logger);

    public bool Contains(Artifact artifact) => File.Exists(GetPath(artifact));

    internal async Task<IDisposable> LockAsync(long artifactId, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(artifactId, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(cancellationToken);
        return new GateRelease(gate);
    }

    // Callers hold the gate from LockAsync.
    internal void Forget(long artifactId) => _integrity.Forget(GetPath(new Artifact(artifactId, "", false, null)));

    private string GetPath(Artifact artifact) => Path.Combine(_options.Value.CacheDirectory, "artifacts", $"{artifact.Id}.zip");

    public async Task<string> GetAsync(Artifact artifact, CancellationToken cancellationToken)
    {
        var path = GetPath(artifact);
        var gate = _gates.GetOrAdd(artifact.Id, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (artifact.Digest is null && _warned.TryAdd(artifact.Id, 0))
                _logger.LogWarning(
                    "Artifact {ArtifactId} has no upstream SHA256 digest; subsequent integrity checks use its locally recorded first download.",
                    artifact.Id);

            var supplied = ArtifactIntegrityStore.GetSuppliedDigest(artifact);
            if (File.Exists(path))
            {
                var expected = supplied ?? await _integrity.ReadRequiredRecordAsync(path, artifact.Id, cancellationToken);
                await _integrity.VerifyAsync(path, artifact.Id, expected, cancellationToken);
                return path;
            }

            if (artifact.Expired) throw new IOException($"Artifact {artifact.Id} has expired and is not cached locally.");

            var recorded = await _integrity.TryReadRecordAsync(path, artifact.Id, cancellationToken);
            if (recorded is not null && supplied is not null)
                ArtifactIntegrityStore.RequireMatch(recorded, supplied, artifact.Id);

            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $"{artifact.Id}.{Guid.NewGuid():N}.tmp");
            try
            {
                var started = Stopwatch.GetTimestamp();
                _logger.LogInformation("Downloading artifact {ArtifactId} ({ArtifactName}).", artifact.Id, artifact.Name);
                await _source.DownloadAsync(artifact, temporary, cancellationToken);
                _logger.LogInformation("Downloaded artifact {ArtifactId} ({ArtifactName}): {Bytes} bytes in {ElapsedMs} ms.",
                    artifact.Id, artifact.Name, new FileInfo(temporary).Length, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                var downloaded = await _integrity.HashAsync(temporary, artifact.Id, cancellationToken);
                if (supplied is not null) ArtifactIntegrityStore.RequireMatch(downloaded.Digest, supplied, artifact.Id);
                if (recorded is not null) ArtifactIntegrityStore.RequireMatch(downloaded.Digest, recorded, artifact.Id);
                return await PublishAsync(path, artifact.Id, supplied, temporary, downloaded, cancellationToken);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        catch
        {
            _integrity.Forget(path);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> PublishAsync(
        string path, long artifactId, string? supplied, string temporary,
        ArtifactIntegrityStore.HashedFile downloaded, CancellationToken cancellationToken)
    {
        var publicationPath = Path.GetFullPath(path);
        var publication = ReferencePublicationGate(publicationPath);
        try
        {
            await publication.Semaphore.WaitAsync(cancellationToken);
            try
            {
                await using var held = await AcquirePublicationLockAsync(path, cancellationToken);
                _integrity.EnsureUnchanged(temporary, artifactId, downloaded);
                if (File.Exists(path))
                    return await VerifyPublishedAsync(path, artifactId, supplied, downloaded.Digest, cancellationToken);

                await _integrity.WriteRecordAsync(path, artifactId, downloaded.Digest, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _integrity.EnsureUnchanged(temporary, artifactId, downloaded);
                try
                {
                    File.Move(temporary, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return await VerifyPublishedAsync(path, artifactId, supplied, downloaded.Digest, cancellationToken);
                }

                _integrity.RememberPublished(path, artifactId, downloaded);
                return path;
            }
            finally
            {
                publication.Semaphore.Release();
            }
        }
        finally
        {
            DereferencePublicationGate(publicationPath, publication);
        }
    }

    private async Task<string> VerifyPublishedAsync(
        string path, long artifactId, string? supplied, string downloaded, CancellationToken cancellationToken)
    {
        var expected = supplied ?? await _integrity.ReadRequiredRecordAsync(path, artifactId, cancellationToken);
        ArtifactIntegrityStore.RequireMatch(downloaded, expected, artifactId);
        await _integrity.VerifyAsync(path, artifactId, expected, cancellationToken);
        return path;
    }

    private sealed class PublicationGate
    {
        public readonly SemaphoreSlim Semaphore = new(1);
        public int References;
    }

    private static PublicationGate ReferencePublicationGate(string path)
    {
        lock (PublicationGates)
        {
            if (!PublicationGates.TryGetValue(path, out var publication))
                PublicationGates.Add(path, publication = new PublicationGate());
            publication.References++;
            return publication;
        }
    }

    private static void DereferencePublicationGate(string path, PublicationGate publication)
    {
        lock (PublicationGates)
        {
            // Waiters retain references so a replacement gate cannot overlap an existing publisher.
            if (--publication.References == 0)
            {
                PublicationGates.Remove(path);
                publication.Semaphore.Dispose();
            }
        }
    }

    private static async Task<FileStream> AcquirePublicationLockAsync(string path, CancellationToken cancellationToken)
    {
        // The lock file must stay in place: deleting it can split cooperating writers across different files.
        var lockPath = path + ".lock";
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() &&
            !OperatingSystem.IsMacOS() && !OperatingSystem.IsFreeBSD())
            throw new PlatformNotSupportedException("Artifact publication requires Windows file sharing or Unix flock.");

        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileStream held;
            try
            {
                var share = OperatingSystem.IsWindows() ? FileShare.None : FileShare.ReadWrite;
                held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
            }
            catch (IOException exception) when (IsLockContention(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
                continue;
            }

            if (OperatingSystem.IsWindows()) return held;

            try
            {
                // FileStream's Unix FileShare lock is best-effort; check flock on this handle itself.
                if (Flock(held.SafeFileHandle.DangerousGetHandle().ToInt32(), LockExclusive | LockNonBlocking) == 0)
                    return held;

                var error = Marshal.GetLastPInvokeError();
                if (!IsUnixLockContention(error))
                    throw new IOException(
                        $"Exclusive file locking is unavailable for '{lockPath}' (errno {error}); artifact publication is disabled.",
                        new Win32Exception(error));
            }
            catch
            {
                held.Dispose();
                throw;
            }

            held.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int descriptor, int operation);

    private static bool IsUnixLockContention(int error) =>
        OperatingSystem.IsLinux() ? error == 11 : error == 35;

    private static bool IsLockContention(IOException exception)
    {
        var code = exception.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 : IsUnixLockContention(code);
    }
}
