using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Keboo.LocalCache.Testing;
using Keboo.LocalCache.Ui;

using Keboo.LocalCache;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NuGet.Packaging;

namespace Keboo.LocalCache.Tests;

public sealed class OfflineFeedTests : IDisposable
{
    private static readonly ConditionalWeakTable<HttpClient, PackageCatalog> Catalogs = new();
    private sealed class ManualTimeProvider : TimeProvider
    {
        internal sealed class Timer(TimerCallback callback, object? state, TimeSpan period) : ITimer
        {
            public TimeSpan Period { get; private set; } = period;
            public void Tick() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) { Period = period; return true; }
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public TaskCompletionSource<Timer> Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(callback, state, period);
            Created.TrySetResult(timer);
            return timer;
        }
    }

    private readonly string _directory = Path.Combine(
        Directory.GetCurrentDirectory(), "TestResults", "offline-" + Guid.NewGuid().ToString("N"));
    private readonly OfflineFakeGitHub _github;
    private string RootCacheDirectory => Path.Combine(_directory, "cache");
    private string CacheDirectory => Path.Combine(RootCacheDirectory, "sources", "project");
    private string SnapshotPath => Path.Combine(CacheDirectory, "visible-runs.json");
    private string RunsPath => Path.Combine(CacheDirectory, "runs.json");

    public OfflineFeedTests()
    {
        Directory.CreateDirectory(_directory);
        _github = new OfflineFakeGitHub(_directory);
    }

    [Test]
    public async Task DiscoveryDoesNotBlockHostStartupOrHealth()
    {
        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.DiscoveryBlock = block;
        var starting = StartAsync();
        try
        {
            var completed = await Task.WhenAny(starting, Task.Delay(TimeSpan.FromSeconds(5)));
            if (completed != starting) block.TrySetResult();
            await Assert.That(completed == starting).IsTrue();
            await using var server = await starting;
            await WaitForDiscoveryAsync(1);
            using var health = await GetJsonAsync(server.Client, "/health");
            await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
            await Assert.That(health.RootElement.GetProperty("lastSuccessfulRefreshUtc").ValueKind).IsEqualTo(JsonValueKind.Null);
            using (var response = await server.Client.GetAsync("/v3/index.json").WaitAsync(TimeSpan.FromSeconds(3)))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                using var index = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                await Assert.That(index.RootElement.GetProperty("version").GetString()).IsEqualTo("3.0.0");
            }
            using var search = await GetJsonAsync(server.Client, "/query?prerelease=true&semVerLevel=2.0.0");
            await Assert.That(search.RootElement.GetProperty("data").GetArrayLength()).IsEqualTo(0);
            using var absent = await server.Client.GetAsync("/flat/alpha/1.0.0/alpha.1.0.0.nupkg");
            await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

            block.TrySetResult();
            _github.DiscoveryBlock = null;
            await RetryUntilHealthyAsync(server.Client);
            using var recovered = await GetJsonAsync(server.Client, "/v3/index.json");
            await Assert.That(recovered.RootElement.GetProperty("version").GetString()).IsEqualTo("3.0.0");
        }
        finally
        {
            block.TrySetResult();
        }
    }

    [Test]
    public async Task PendingContentReturnsEmptySnapshotThenServesVerifiedPackageAfterWorkCompletes()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        _github.BlockDownloadForArtifact = _github.PackagesArtifact(100).Id;
        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.DownloadBlock = block;
        await using var server = await StartAsync();
        try
        {
            var request = server.Client.GetAsync("/flat/alpha/index.json");
            await _github.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var search = await GetJsonAsync(server.Client, "/query?prerelease=true&semVerLevel=2.0.0");
            await Assert.That(search.RootElement.GetProperty("data").GetArrayLength()).IsEqualTo(0);

            var catalog = server.App.Services.GetRequiredService<PackageCatalog>();
            block.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await catalog.WaitForBackgroundWorkAsync(timeout.Token);
            using var health = await GetJsonAsync(server.Client, "/health");
            await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("ok");
            using var index = JsonDocument.Parse(await server.Client.GetStringAsync("/flat/alpha/index.json"));
            var version = index.RootElement.GetProperty("versions")[0].GetString()!;
            var bytes = await server.Client.GetByteArrayAsync(PackageUrl("alpha", version));
            using var package = new PackageArchiveReader(new MemoryStream(bytes));
            await Assert.That(package.GetIdentity().Id).IsEqualTo("Alpha");
            await Assert.That(package.GetIdentity().Version.ToNormalizedString()).IsEqualTo(version);
        }
        finally
        {
            block.TrySetResult();
        }
    }

    [Test]
        public async Task StartupAndCoalescedRefreshPublishOnlyPreparedPackages()
        {
            _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
            _github.OpenPullRequests = [new(1)];
            await using var server = await StartAsync();
            var loader = server.App.Services.GetRequiredService<OverviewLoader>();
            await loader.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var oldVersion = await SingleVersionAsync(server.Client, "alpha");
            var oldBytes = await server.Client.GetByteArrayAsync(PackageUrl("alpha", oldVersion));
            var next = _github.AddBuild(200, 1, "Alpha");
            _github.Runs = [next];
            _github.BlockDownloadForArtifact = _github.PackagesArtifact(200).Id;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _github.DownloadBlock = release;
            var management = server.App.Services.GetRequiredService<IManagementService>();
            try
            {
                var first = management.RefreshAsync();
                await _github.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var second = management.RefreshAsync();
                await Assert.That(first.IsCompleted).IsFalse();
                await Assert.That(second.IsCompleted).IsFalse();
                await Assert.That(await SingleVersionAsync(server.Client, "alpha")).IsEqualTo(oldVersion);
                var retainedBytes = await server.Client.GetByteArrayAsync(PackageUrl("alpha", oldVersion));
                await Assert.That(retainedBytes.SequenceEqual(oldBytes)).IsTrue();
                var discoveryCalls = _github.DiscoveryCalls;
                using var search = await GetJsonAsync(server.Client, "/query?prerelease=true&semVerLevel=2.0.0");
                await Assert.That(search.RootElement.GetProperty("data").GetArrayLength()).IsEqualTo(1);
                await Assert.That(_github.DiscoveryCalls).IsEqualTo(discoveryCalls);
                release.TrySetResult();
                var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.That(results[0].Succeeded).IsTrue();
                await Assert.That(results[1].Sources.Single().Coalesced).IsTrue();
                var version = await SingleVersionAsync(server.Client, "alpha");
                await Assert.That(version).IsNotEqualTo(oldVersion);
                var bytes = await server.Client.GetByteArrayAsync(PackageUrl("alpha", version));
                using var package = new PackageArchiveReader(new MemoryStream(bytes));
                await Assert.That(package.GetIdentity().Version.ToNormalizedString()).IsEqualTo(version);
            }
            finally { release.TrySetResult(); }
        }

        [Test]
        public async Task FailedRefreshRetainsTheLastPublishedSnapshot()
        {
            _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
            _github.OpenPullRequests = [new(1)];
            await using var server = await StartAsync();
            await server.App.Services.GetRequiredService<OverviewLoader>().Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var version = await SingleVersionAsync(server.Client, "alpha");
            _github.DiscoveryError = new IOException("Synthetic offline failure.");
            var refresh = await server.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            await Assert.That(refresh.Succeeded).IsFalse();
            await Assert.That(await SingleVersionAsync(server.Client, "alpha")).IsEqualTo(version);
            var bytes = await server.Client.GetByteArrayAsync(PackageUrl("alpha", version));
            using var package = new PackageArchiveReader(new MemoryStream(bytes));
            await Assert.That(package.GetIdentity().Id).IsEqualTo("Alpha");
            using var health = await GetJsonAsync(server.Client, "/health");
            await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        }

        [Test]
        public async Task TimerAndManualRefreshShareTheSameDiscovery()
        {
            var clock = new ManualTimeProvider();
            _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
            _github.OpenPullRequests = [new(1)];
            await using var server = await StartAsync(timeProvider: clock);
            var loader = server.App.Services.GetRequiredService<OverviewLoader>();
            await loader.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await loader.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var timer = await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(timer.Period).IsEqualTo(TimeSpan.FromMinutes(10));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _github.DiscoveryEntered = entered;
            _github.DiscoveryBlock = release;
            var previousCalls = _github.DiscoveryCalls;
            try
            {
                timer.Tick();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var manual = server.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
                await Assert.That(manual.IsCompleted).IsFalse();
                release.TrySetResult();
                var result = await manual.WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.That(result.Sources.Single().Coalesced).IsTrue();
                await Assert.That(_github.DiscoveryCalls).IsEqualTo(previousCalls + 1);
            }
            finally { release.TrySetResult(); }
        }
    [Test]
    public async Task ProgrammingErrorsAreNotTreatedAsOrdinaryDiscoveryFailures()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<OverviewLoader>().Completion.WaitAsync(TimeSpan.FromSeconds(10));
        var version = await SingleVersionAsync(server.Client, "alpha");
        _github.DiscoveryError = new InvalidOperationException("Synthetic programming error.");
        await Assert.That(async () => await server.App.Services.GetRequiredService<IManagementService>().RefreshAsync())
            .ThrowsExactly<InvalidOperationException>();
        await Assert.That(await SingleVersionAsync(server.Client, "alpha")).IsEqualTo(version);
    }

    [Test]
    public async Task RestartRestoresPublishedPackagesBeforeBlockedDiscoveryCompletes()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var first = await StartAsync())
        {
            await first.App.Services.GetRequiredService<OverviewLoader>().Completion.WaitAsync(TimeSpan.FromSeconds(10));
            version = await SingleVersionAsync(first.Client, "alpha");
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.DiscoveryEntered = entered;
        _github.DiscoveryBlock = release;
        try
        {
            await using var restarted = await StartAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(await SingleVersionAsync(restarted.Client, "alpha")).IsEqualTo(version);
            var bytes = await restarted.Client.GetByteArrayAsync(PackageUrl("alpha", version));
            using var package = new PackageArchiveReader(new MemoryStream(bytes));
            await Assert.That(package.GetIdentity().Id).IsEqualTo("Alpha");
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    public async Task EvictionWaitsForReadersAndPollingDoesNotRestoreTheBuild()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<OverviewLoader>().Completion.WaitAsync(TimeSpan.FromSeconds(10));
        var catalog = server.App.Services.GetRequiredService<PackageCatalog>();
        var version = await SingleVersionAsync(server.Client, "alpha");
        var source = catalog.Sources.Single();
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRetired() => retired.TrySetResult();
        source.PublishedChanged += OnRetired;
        var lease = catalog.BeginFeedRequest();
        try
        {
            var entry = (await catalog.GetPackagesAsync(CancellationToken.None)).Single();
            var path = await catalog.GetPackagePathAsync(entry.Id, entry.Build, CancellationToken.None);
            var removal = Task.Run(() => server.App.Services.GetRequiredService<ICacheEvictionService>()
                .RemoveBuildAsync(source.Name, 100, 1));
            await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(removal.IsCompleted).IsFalse();
            await Assert.That(File.Exists(path)).IsTrue();
            using (var missing = await server.Client.GetAsync(PackageUrl("alpha", version)))
                await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            lease.Dispose();
            lease = null!;
            var result = await removal.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(result.RemovedCount).IsEqualTo(1);
            var calls = _github.DiscoveryCalls;
            using (var missing = await server.Client.GetAsync("/flat/alpha/index.json"))
                await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(_github.DiscoveryCalls).IsEqualTo(calls);
            var refresh = await server.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            await Assert.That(refresh.Succeeded).IsTrue();
            await Assert.That(await SingleVersionAsync(server.Client, "alpha")).IsEqualTo(version);
        }
        finally
        {
            lease?.Dispose();
            source.PublishedChanged -= OnRetired;
        }
    }

    [Test]
    public async Task ShutdownWaitsForTimedOutContentWorkToReleaseItsFile()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        _github.BlockDownloadForArtifact = _github.PackagesArtifact(100).Id;
        _github.DownloadBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.DownloadCleanupBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = await StartAsync();
        Task? shutdown = null;
        try
        {
            var request = server.Client.GetAsync("/flat/alpha/index.json");
            await _github.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

            var temporary = Directory.GetFiles(Path.Combine(CacheDirectory, "artifacts"), "*.tmp").Single();
            shutdown = server.DisposeAsync().AsTask();
            await _github.DownloadCleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(shutdown.IsCompleted).IsFalse();
            await Assert.That(File.Exists(temporary)).IsTrue();
            _github.DownloadCleanupBlock.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(File.Exists(temporary)).IsFalse();
        }
        finally
        {
            _github.DownloadBlock.TrySetResult();
            _github.DownloadCleanupBlock.TrySetResult();
            if (shutdown is null) await server.DisposeAsync();
            else await shutdown;
        }
    }

    [Test]
    public async Task FailedDiscoveryReturnsEmptyFeedWithoutRequestDrivenRetries()
    {
        _github.DiscoveryError = new IOException("Synthetic network outage.");
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        var initialCalls = _github.DiscoveryCalls;
        using (var index = await GetJsonAsync(server.Client, "/v3/index.json"))
            await Assert.That(index.RootElement.GetProperty("resources").GetArrayLength()).IsGreaterThan(0);
        foreach (var path in new[] { "/flat/alpha/index.json", "/registration/alpha/index.json" })
        {
            using var response = await server.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        using (var builds = await GetJsonAsync(server.Client, "/builds"))
            await Assert.That(builds.RootElement.GetArrayLength()).IsEqualTo(0);
        foreach (var path in new[] { "/query?prerelease=false", "/query?prerelease=true&semVerLevel=2.0.0", "/autocomplete" })
        {
            using var result = await GetJsonAsync(server.Client, path);
            await Assert.That(result.RootElement.GetProperty("data").GetArrayLength()).IsEqualTo(0);
        }
        using (var head = await server.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/flat/alpha/index.json")))
        {
            await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        }
        await Assert.That(_github.DiscoveryCalls).IsEqualTo(initialCalls);
        using var health = await GetJsonAsync(server.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That(health.RootElement.GetProperty("lastSuccessfulRefreshUtc").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("gh auth status");
    }

    [Test]
    public async Task CachedPackagesSurviveRestartAndRecoveryUpdatesVisibility()
    {
        var first = _github.AddBuild(100, 1, "Alpha");
        var second = _github.AddBuild(200, 2, "Beta");
        _github.Runs = [first, second];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        byte[] alphaBytes;
        DateTimeOffset lastSuccess;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            alphaBytes = await online.Client.GetByteArrayAsync(PackageUrl("alpha", alphaVersion));
            await RetryVersionAsync(online.Client, "beta");
            using var health = await GetJsonAsync(online.Client, "/health");
            await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("ok");
            lastSuccess = health.RootElement.GetProperty("lastSuccessfulRefreshUtc").GetDateTimeOffset();
        }

        var historicalBeforeFailure = await File.ReadAllTextAsync(RunsPath);
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using (var offline = await StartAsync())
        {
            await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
            var calls = _github.DiscoveryCalls;
            using (var index = await offline.Client.GetAsync("/v3/index.json"))
            {
                await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(index.Headers.GetValues("X-127Cache-Status").Single()).IsEqualTo("degraded");
            }
            await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(alphaVersion);
            var restored = await offline.Client.GetByteArrayAsync(PackageUrl("alpha", alphaVersion));
            await Assert.That(restored.SequenceEqual(alphaBytes)).IsTrue();
            using var registration = await GetJsonAsync(offline.Client, "/registration/alpha/index.json");
            await Assert.That(registration.RootElement.GetProperty("count").GetInt32()).IsEqualTo(1);
            using var search = await GetJsonAsync(offline.Client, "/query?prerelease=true&semVerLevel=2.0.0");
            await Assert.That(search.RootElement.GetProperty("totalHits").GetInt32()).IsEqualTo(2);
            await Assert.That(_github.DiscoveryCalls).IsEqualTo(calls);
            await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
            using (var health = await GetJsonAsync(offline.Client, "/health"))
            {
                await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
                await Assert.That(health.RootElement.GetProperty("lastSuccessfulRefreshUtc").GetDateTimeOffset()).IsEqualTo(lastSuccess);
                await Assert.That(health.RootElement.GetProperty("availableCachedBuilds").GetInt32()).IsEqualTo(2);
                await Assert.That(health.RootElement.GetProperty("unavailableBuilds").GetInt32()).IsEqualTo(0);
            }
            await Assert.That(await File.ReadAllTextAsync(RunsPath)).IsEqualTo(historicalBeforeFailure);

            _github.DiscoveryError = null;
            _github.OpenPullRequests = [new(2)];
            var recovery = await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            await Assert.That(recovery.Succeeded).IsTrue();
            await SingleVersionAsync(offline.Client, "beta");
            using (var health = await GetJsonAsync(offline.Client, "/health"))
                await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("ok");
            using var closed = await offline.Client.GetAsync("/flat/alpha/index.json");
            await Assert.That(closed.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(RunsPath));
            await Assert.That(saved.RootElement.GetProperty("runs").GetArrayLength()).IsEqualTo(2);
        }

        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var secondOffline = await StartAsync();
        await secondOffline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var noLongerVisible = await secondOffline.Client.GetAsync("/flat/alpha/index.json");
        await Assert.That(noLongerVisible.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await SingleVersionAsync(secondOffline.Client, "beta");
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
    }

    [Test]
    public async Task ReleasedMainDiskCacheWorksOfflineWithUncertainMembership()
    {
        // Generated by PackageCatalog.GetPackagesAsync at released-main 76253625ee24b80301555e4663c4fb6b99bd6317,
        // using that revision's FakeGitHub and two sequential successful runs of PR 755.
        // Regenerate with scripts/New-ReleasedCacheFixture.ps1.
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ReleasedMain-7625362.zip");
        ZipFile.ExtractToDirectory(fixture, CacheDirectory);
        var runsBefore = await File.ReadAllBytesAsync(RunsPath);
        await Assert.That(File.Exists(SnapshotPath)).IsFalse();
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;

        await using var server = await StartAsync();
        using var index = await CatalogTestSynchronization.GetWhenSettledAsync(server.Client,
            server.App.Services.GetRequiredService<PackageCatalog>(), "/flat/velopack/index.json");
        await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(index.Headers.GetValues("X-127Cache-Status").Single()).Contains("degraded");
        await Assert.That(index.Headers.GetValues("X-127Cache-Membership").Single()).IsEqualTo("unknown");
        await Assert.That(index.Headers.GetValues("X-127Cache-Provenance").Single()).IsEqualTo("legacy-unverified");
        using var json = JsonDocument.Parse(await index.Content.ReadAsStringAsync());
        var versions = json.RootElement.GetProperty("versions").EnumerateArray().Select(x => x.GetString()!).ToArray();
        await Assert.That(versions).IsEquivalentTo(new[]
        {
            "1.3.67-gabcdef0.pr.755.run.r0000000000000000099.attempt.1.artifact.3",
            "1.3.67-gabcdef0.pr.755.run.r0000000000000000100.attempt.1.artifact.2"
        });
        foreach (var version in versions)
        {
            using var response = await server.Client.GetAsync(PackageUrl("velopack", version));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using var package = new PackageArchiveReader(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            await Assert.That(package.GetIdentity().Version.ToNormalizedString()).IsEqualTo(version);
        }
        using var health = await GetJsonAsync(server.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That(health.RootElement.GetProperty("membership").GetString()).IsEqualTo("unknown");
        await Assert.That(health.RootElement.GetProperty("provenance").GetString()).IsEqualTo("legacy-unverified");
        await Assert.That(health.RootElement.GetProperty("lastSuccessfulRefreshUtc").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("membership");
        await Assert.That((await File.ReadAllBytesAsync(RunsPath)).SequenceEqual(runsBefore)).IsTrue();
        await Assert.That(File.Exists(SnapshotPath)).IsFalse();
        await Assert.That(_github.DownloadCalls).IsEqualTo(0);
        using (var search = await server.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0"))
            await Assert.That(search.StatusCode).IsEqualTo(HttpStatusCode.OK);

        _github.DiscoveryError = null;
        _github.OpenPullRequests = [];
        await server.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        using var closed = await server.Client.GetAsync("/flat/velopack/index.json");
        await Assert.That(closed.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(File.Exists(SnapshotPath)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PartialVersionsExposeOnlyVerifiedPackages(bool corrupt)
    {
        var old = _github.AddBuild(100, 1, "Alpha");
        var latest = _github.AddBuild(101, 1, "Alpha", "Beta");
        _github.Runs = [latest, old];
        _github.OpenPullRequests = [new(1)];
        string oldVersion;
        string latestVersion;
        await using (var online = await StartAsync(runIds: [100]))
        {
            var versions = await RetryVersionsAsync(online.Client, "alpha");
            await Assert.That(versions.Length).IsEqualTo(2);
            oldVersion = versions.Single(x => x.Contains(".run.r0000000000000000100.", StringComparison.Ordinal));
            latestVersion = versions.Single(x => x != oldVersion);
        }
        var oldPackage = CachedPackagePath(100, 1, "alpha", oldVersion);
        if (corrupt) await File.WriteAllTextAsync(oldPackage, "corrupt-package");
        else File.Delete(oldPackage);
        File.Delete(Path.Combine(CacheDirectory, "artifacts", _github.PackagesArtifact(100).Id + ".zip"));
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync(runIds: [100]);
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        foreach (var path in new[] { "/flat/alpha/index.json", "/registration/alpha/index.json" })
        {
            using var response = await offline.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        using (var missing = await offline.Client.GetAsync(PackageUrl("alpha", oldVersion)))
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using (var package = await offline.Client.GetAsync(PackageUrl("alpha", latestVersion)))
            await Assert.That(package.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var other = await offline.Client.GetAsync("/flat/beta/index.json"))
        {
            await Assert.That(other.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(other.Headers.GetValues("X-127Cache-Status").Single()).IsEqualTo("degraded-partial");
        }
        using var aggregate = await offline.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0");
        using var search = JsonDocument.Parse(await aggregate.Content.ReadAsStringAsync());
        await Assert.That(search.RootElement.GetProperty("totalHits").GetInt32()).IsEqualTo(2);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("unavailablePackages").GetInt32()).IsEqualTo(1);
        if (corrupt) await Assert.That(await File.ReadAllTextAsync(oldPackage)).IsEqualTo("corrupt-package");
    }

    [Test]
    public async Task LegacyCatalogAloneCannotEstablishWorkflowIdentity()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ReleasedMain-7625362.zip");
        ZipFile.ExtractToDirectory(fixture, CacheDirectory);
        File.Delete(RunsPath);
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var index = await server.Client.GetAsync("/flat/velopack/index.json");
        await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(File.Exists(Path.Combine(CacheDirectory, "catalog.json"))).IsTrue();
        await Assert.That(File.Exists(SnapshotPath)).IsFalse();
    }

    [Test]
    public async Task LegacyPinnedRunWithoutWorkflowProofFailsClosedUntilLiveCorroboration()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync(runIds: [100]))
            version = await RetryVersionAsync(online.Client, "alpha");
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(SnapshotPath))!.AsObject();
        snapshot["schemaVersion"] = 1;
        foreach (var run in snapshot["runs"]!.AsArray()) run!.AsObject().Remove("workflowVerified");
        await File.WriteAllTextAsync(SnapshotPath, snapshot.ToJsonString(JsonSettings.Options));
        var runs = JsonNode.Parse(await File.ReadAllTextAsync(RunsPath))!.AsObject();
        runs.Remove("schemaVersion");
        foreach (var run in runs["runs"]!.AsArray()) run!.AsObject().Remove("workflowVerified");
        await File.WriteAllTextAsync(RunsPath, runs.ToJsonString(JsonSettings.Options));
        var originalSnapshot = await File.ReadAllBytesAsync(SnapshotPath);
        var originalRuns = await File.ReadAllBytesAsync(RunsPath);
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;

        await using var offline = await StartAsync(runIds: [100]);
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        foreach (var route in new[] { "/flat/alpha/index.json", "/registration/alpha/index.json", PackageUrl("alpha", version) })
        {
            using var response = await offline.Client.GetAsync(route);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        using (var health = await GetJsonAsync(offline.Client, "/health"))
            await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("workflow");
        await Assert.That((await File.ReadAllBytesAsync(SnapshotPath)).SequenceEqual(originalSnapshot)).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(RunsPath)).SequenceEqual(originalRuns)).IsTrue();

        _github.DiscoveryError = null;
        _github.FailDownloads = false;
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
        using var repairedRuns = JsonDocument.Parse(await File.ReadAllTextAsync(RunsPath));
        await Assert.That(repairedRuns.RootElement.GetProperty("runs")[0].GetProperty("workflowVerified").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task ObservedPinnedWorkflowMismatchRemainsBlockedAfterOfflineRestart()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        byte[] snapshot;
        await using (var online = await StartAsync(runIds: [100]))
        {
            version = await RetryVersionAsync(online.Client, "alpha");
            snapshot = await File.ReadAllBytesAsync(SnapshotPath);
            var failureType = typeof(PackageCatalog).Assembly.GetType("Keboo.LocalCache.PinnedRunWorkflowException")!;
            _github.DiscoveryError = (Exception)Activator.CreateInstance(failureType, nonPublic: true)!;
            var failure = await online.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            await Assert.That(failure.Succeeded).IsFalse();
            using var index = await online.Client.GetAsync("/flat/alpha/index.json");
            await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }

        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var offline = await StartAsync(runIds: [100]);
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        foreach (var route in new[] { "/flat/alpha/index.json", PackageUrl("alpha", version) })
        {
            using var response = await offline.Client.GetAsync(route);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Assert.That((await File.ReadAllBytesAsync(SnapshotPath)).SequenceEqual(snapshot)).IsTrue();
        _github.DiscoveryError = null;
        var recovery = await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(recovery.Succeeded).IsTrue();
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
    }

    [Test]
    public async Task AmbiguousLegacyPinIsExcludedWithoutClaimingOtherIndexesComplete()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        await using (var online = await StartAsync(runIds: [200]))
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
        }
        foreach (var path in new[] { SnapshotPath, RunsPath })
        {
            var file = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            file["schemaVersion"] = 1;
            foreach (var run in file["runs"]!.AsArray()) run!.AsObject().Remove("workflowVerified");
            await File.WriteAllTextAsync(path, file.ToJsonString(JsonSettings.Options));
        }
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var offline = await StartAsync(runIds: [200]);
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var alphaIndex = await offline.Client.GetAsync("/flat/alpha/index.json"))
            await Assert.That(alphaIndex.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var alpha = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion)))
        {
            await Assert.That(alpha.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(alpha.Headers.GetValues("X-127Cache-Provenance").Single()).IsEqualTo("incomplete");
        }
        using (var beta = await offline.Client.GetAsync(PackageUrl("beta", betaVersion)))
            await Assert.That(beta.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("provenance").GetString()).IsEqualTo("incomplete");
    }

    [Test]
    public async Task LiveCorroborationVerifiesLegacyRunArtifactAssociation()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
        }

        foreach (var path in new[] { SnapshotPath, RunsPath })
        {
            var file = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            file["schemaVersion"] = 1;
            var runs = file["runs"]!.AsArray();
            var alpha = runs.Single(run => run!["runId"]!.GetValue<long>() == 100)!.AsObject();
            var beta = runs.Single(run => run!["runId"]!.GetValue<long>() == 200)!.AsObject();
            alpha["packages"] = beta["packages"]!.DeepClone();
            foreach (var run in runs) run!.AsObject().Remove("workflowVerified");
            await File.WriteAllTextAsync(path, file.ToJsonString(JsonSettings.Options));
        }
        var queriesBefore = _github.ArtifactQueries.Length;

        await using var server = await StartAsync();
        await RetryUntilHealthyAsync(server.Client, validateContent: true);
        await Assert.That(await SingleVersionAsync(server.Client, "alpha")).IsEqualTo(alphaVersion);
        await Assert.That(await SingleVersionAsync(server.Client, "beta")).IsEqualTo(betaVersion);
        await Assert.That(_github.ArtifactQueries.Skip(queriesBefore).ToArray()).Contains(100L);
        using var repairedRuns = JsonDocument.Parse(await File.ReadAllTextAsync(RunsPath));
        var repaired = repairedRuns.RootElement.GetProperty("runs").EnumerateArray()
            .Single(run => run.GetProperty("runId").GetInt64() == 100);
        await Assert.That(repaired.GetProperty("workflowVerified").GetBoolean()).IsTrue();
        await Assert.That(repaired.GetProperty("packages").GetProperty("id").GetInt64())
            .IsEqualTo(_github.PackagesArtifact(100).Id);
    }

    [Test]
    public async Task CatalogOnlyCachedRunsRecoverWhenLiveWorkflowCorroboratesThem()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ReleasedMain-7625362.zip");
        ZipFile.ExtractToDirectory(fixture, CacheDirectory);
        var saved = JsonSerializer.Deserialize<RunArtifactsFile>(await File.ReadAllTextAsync(RunsPath), JsonSettings.Options)!;
        File.Delete(RunsPath);
        foreach (var run in saved.Runs)
            _github.AddArtifactMetadata(run.RunId, run.VersionArtifact, run.Packages);
        _github.OpenPullRequests = [new(755)];
        _github.Runs = [
            new(100, 1, "head", "completed", "success", "pull_request", [new(755)]),
            new(99, 1, "old", "completed", "success", "pull_request", [new(755)])
        ];
        _github.FailDownloads = true;

        await using var server = await StartAsync();
        await RetryUntilHealthyAsync(server.Client, validateContent: true);
        await Assert.That(await VersionsAsync(server.Client, "velopack")).IsEquivalentTo(new[]
        {
            "1.3.67-gabcdef0.pr.755.run.r0000000000000000100.attempt.1.artifact.2"
        });
        await Assert.That(_github.ArtifactQueries).IsEquivalentTo(new long[] { 99, 100 });
        await Assert.That(File.Exists(SnapshotPath)).IsTrue();
        await Assert.That(_github.DownloadCalls).IsEqualTo(0);
    }

    [Test]
    public async Task HungConcurrentDiscoveryDoesNotBlockUsableCachedFeedAndIsRetried()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await WaitForHealthErrorAsync(offline.Client, "gh auth status");

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.DiscoveryBlock = block;
        _github.DiscoveryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = _github.DiscoveryCalls;
        var refresh = offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await _github.DiscoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var requests = new[]
        {
            "/v3/index.json", "/flat/alpha/index.json", "/registration/alpha/index.json", PackageUrl("alpha", version)
        }.Select(path => offline.Client.GetAsync(path)).ToArray();
        try
        {
            var responses = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(3));
            foreach (var response in responses)
            {
                using (response)
                {
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await Assert.That(response.Headers.GetValues("X-127Cache-Status").Single()).Contains("degraded");
                }
            }
            await Assert.That(_github.DiscoveryCalls).IsEqualTo(before + 1);
        }
        finally
        {
            block.TrySetResult();
        }
        await refresh;
        _github.DiscoveryBlock = null;
        var after = _github.DiscoveryCalls;
        using (var retry = await offline.Client.GetAsync("/flat/alpha/index.json"))
            await Assert.That(retry.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(_github.DiscoveryCalls).IsEqualTo(after);
        _github.DiscoveryError = null;
        _github.FailDownloads = false;
        var recovered = await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(recovered.Succeeded).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task HungArtifactDownloadDoesNotBlockUnrelatedCachedRequests(bool blockVersionArtifact, bool alphaRawOnly)
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        byte[] alphaBytes;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
            alphaBytes = await online.Client.GetByteArrayAsync(PackageUrl("alpha", alphaVersion));
        }

        if (alphaRawOnly)
            Directory.Delete(Path.GetDirectoryName(CachedPackagePath(100, 1, "alpha", alphaVersion))!, recursive: true);
        var blockedArtifact = blockVersionArtifact ? _github.VersionArtifact(200) : _github.PackagesArtifact(200);
        File.Delete(Path.Combine(CacheDirectory, "artifacts", blockedArtifact.Id + ".zip"));
        if (blockVersionArtifact)
        {
            var catalogPath = Path.Combine(CacheDirectory, "catalog.json");
            var catalog = JsonSerializer.Deserialize<CatalogFile>(await File.ReadAllTextAsync(catalogPath), JsonSettings.Options)!;
            catalog.Builds.RemoveAll(build => build.RunId == 200);
            await JsonSettings.WriteAtomicAsync(catalogPath, catalog, CancellationToken.None);
        }
        else
        {
            File.Delete(CachedPackagePath(200, 2, "beta", betaVersion));
        }

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.BlockDownloadForArtifact = blockedArtifact.Id;
        _github.DownloadBlock = block;
        await using var server = await StartAsync();
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var triggering = server.Client.GetAsync("/flat/beta/index.json", requestTimeout.Token);
        try
        {
            await _github.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var downloadsWhileBlocked = _github.DownloadCalls;
            var alphaIndex = server.Client.GetAsync("/flat/alpha/index.json", requestTimeout.Token);
            var alphaRegistration = server.Client.GetAsync("/registration/alpha/index.json", requestTimeout.Token);
            var alphaPackage = server.Client.GetAsync(PackageUrl("alpha", alphaVersion), requestTimeout.Token);
            var search = server.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0", requestTimeout.Token);
            var health = server.Client.GetAsync("/health", requestTimeout.Token);
            var responses = await Task.WhenAll(alphaIndex, alphaRegistration, alphaPackage, search, health)
                .WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                if (alphaRawOnly)
                {
                    await Assert.That(responses[0].StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                    await Assert.That(responses[1].StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                    await Assert.That(responses[2].StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                }
                else
                {
                    await Assert.That(responses[0].StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var flat = JsonDocument.Parse(await responses[0].Content.ReadAsStringAsync());
                    await Assert.That(flat.RootElement.GetProperty("versions")[0].GetString()).IsEqualTo(alphaVersion);
                    await Assert.That(responses[1].StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var registration = JsonDocument.Parse(await responses[1].Content.ReadAsStringAsync());
                    await Assert.That(registration.RootElement.GetProperty("items")[0].GetProperty("items")[0]
                        .GetProperty("catalogEntry").GetProperty("version").GetString()).IsEqualTo(alphaVersion);
                    await Assert.That(responses[2].StatusCode).IsEqualTo(HttpStatusCode.OK);
                    var delivered = await responses[2].Content.ReadAsByteArrayAsync();
                    await Assert.That(delivered.SequenceEqual(alphaBytes)).IsTrue();
                    using var package = new PackageArchiveReader(new MemoryStream(delivered));
                    await Assert.That(package.GetIdentity().Version.ToNormalizedString()).IsEqualTo(alphaVersion);
                }
                await Assert.That(_github.DownloadCalls).IsEqualTo(downloadsWhileBlocked);
                await Assert.That(responses[3].StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(responses[4].StatusCode).IsEqualTo(HttpStatusCode.OK);
                using var status = JsonDocument.Parse(await responses[4].Content.ReadAsStringAsync());
                await Assert.That(status.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
        finally
        {
            block.TrySetResult();
        }
        using (var first = await triggering.WaitAsync(TimeSpan.FromSeconds(10))) { }
        _github.DownloadBlock = null;
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        await Assert.That(await SingleVersionAsync(server.Client, "alpha")).IsEqualTo(alphaVersion);
        await Assert.That(await SingleVersionAsync(server.Client, "beta")).IsEqualTo(betaVersion);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HeldCatalogGateDoesNotBlockCachedFeedOrHealth(bool offlineMode)
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        byte[] original;
        await using (var online = await StartAsync())
        {
            version = await RetryVersionAsync(online.Client, "alpha");
            original = await online.Client.GetByteArrayAsync(PackageUrl("alpha", version));
        }
        if (offlineMode) _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var offline = await StartAsync();
        if (offlineMode) await WaitForHealthErrorAsync(offline.Client, "gh auth status");
        else await RetryUntilHealthyAsync(offline.Client, validateContent: true);
        var catalog = offline.App.Services.GetRequiredService<PackageCatalog>();
        var engine = ((IReadOnlyList<SourceCatalog>)typeof(PackageCatalog).GetProperty("_engines", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(catalog)!).Single();
        var gate = (SemaphoreSlim)typeof(SourceCatalog).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(engine)!;
        await gate.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var responses = await Task.WhenAll(
                offline.Client.GetAsync("/flat/alpha/index.json", timeout.Token),
                offline.Client.GetAsync(PackageUrl("alpha", version), timeout.Token)).WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                await Assert.That(responses[0].StatusCode).IsEqualTo(HttpStatusCode.OK);
                using var index = JsonDocument.Parse(await responses[0].Content.ReadAsStringAsync());
                await Assert.That(index.RootElement.GetProperty("versions")[0].GetString()).IsEqualTo(version);
                await Assert.That(responses[1].StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await responses[1].Content.ReadAsByteArrayAsync()).SequenceEqual(original)).IsTrue();
                using var status = await GetJsonAsync(offline.Client, "/health").WaitAsync(TimeSpan.FromSeconds(3));
                await Assert.That(status.RootElement.GetProperty("status").GetString())
                    .IsEqualTo(offlineMode ? "degraded" : "ok");
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
        finally
        {
            gate.Release();
        }
        if (!offlineMode) await RetryUntilHealthyAsync(offline.Client, validateContent: true);
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HeldRawArtifactGateDoesNotBlockUnrelatedOfflinePackages(bool versionArtifact)
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        byte[] alphaBytes;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
            alphaBytes = await online.Client.GetByteArrayAsync(PackageUrl("alpha", alphaVersion));
        }

        var betaPath = CachedPackagePath(200, 2, "beta", betaVersion);
        if (versionArtifact)
        {
            var catalogPath = Path.Combine(CacheDirectory, "catalog.json");
            var catalog = JsonSerializer.Deserialize<CatalogFile>(await File.ReadAllTextAsync(catalogPath), JsonSettings.Options)!;
            catalog.Builds.RemoveAll(build => build.RunId == 200);
            await JsonSettings.WriteAtomicAsync(catalogPath, catalog, CancellationToken.None);
        }
        else
            File.Delete(betaPath);

        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        ArtifactCache blockedCache;
        var packageCache = offline.App.Services.GetRequiredService<PackageCatalog>().GetPackageCache();
        var artifactId = versionArtifact ? _github.VersionArtifact(200).Id : _github.PackagesArtifact(200).Id;
        if (versionArtifact)
        {
            var caches = (ConcurrentDictionary<long, ArtifactCache>)typeof(PackageCache)
                .GetField("_versionArtifactCaches", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(packageCache)!;
            blockedCache = caches.GetOrAdd(artifactId,
                _ => new ArtifactCache(offline.App.Services.GetRequiredService<IOptions<ProxyOptions>>(), _github));
        }
        else
        {
            blockedCache = (ArtifactCache)typeof(PackageCache).GetMethod("PackageArtifactCache", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(packageCache, [artifactId])!;
        }
        var gates = (ConcurrentDictionary<long, SemaphoreSlim>)typeof(ArtifactCache)
            .GetField("_gates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(blockedCache)!;
        var gate = gates.GetOrAdd(artifactId, _ => new SemaphoreSlim(1));
        await gate.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var responses = await Task.WhenAll(
                offline.Client.GetAsync("/flat/alpha/index.json", timeout.Token),
                offline.Client.GetAsync("/registration/alpha/index.json", timeout.Token),
                offline.Client.GetAsync(PackageUrl("alpha", alphaVersion), timeout.Token),
                offline.Client.GetAsync("/flat/beta/index.json", timeout.Token),
                offline.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0", timeout.Token),
                offline.Client.GetAsync("/health", timeout.Token)).WaitAsync(TimeSpan.FromSeconds(4));
            try
            {
                await Assert.That(responses[0].StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(responses[0].Headers.GetValues("X-127Cache-Status").Single()).Contains("degraded");
                using var flat = JsonDocument.Parse(await responses[0].Content.ReadAsStringAsync());
                await Assert.That(flat.RootElement.GetProperty("versions")[0].GetString()).IsEqualTo(alphaVersion);
                await Assert.That(responses[1].StatusCode).IsEqualTo(HttpStatusCode.OK);
                using var registration = JsonDocument.Parse(await responses[1].Content.ReadAsStringAsync());
                await Assert.That(registration.RootElement.GetProperty("items")[0].GetProperty("items")[0]
                    .GetProperty("catalogEntry").GetProperty("version").GetString()).IsEqualTo(alphaVersion);
                await Assert.That(responses[2].StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await responses[2].Content.ReadAsByteArrayAsync()).SequenceEqual(alphaBytes)).IsTrue();
                if (responses[3].StatusCode == HttpStatusCode.OK)
                {
                    using var beta = JsonDocument.Parse(await responses[3].Content.ReadAsStringAsync());
                    await Assert.That(beta.RootElement.GetProperty("versions")[0].GetString()).IsEqualTo(betaVersion);
                }
                else
                    await Assert.That(responses[3].StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                await Assert.That(responses[4].StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(responses[5].StatusCode).IsEqualTo(HttpStatusCode.OK);
                using var health = JsonDocument.Parse(await responses[5].Content.ReadAsStringAsync());
                await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
        finally
        {
            gate.Release();
        }

        _github.DiscoveryError = null;
        _github.FailDownloads = false;
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(alphaVersion);
        await Assert.That(await SingleVersionAsync(offline.Client, "beta")).IsEqualTo(betaVersion);
        await Assert.That(File.Exists(betaPath)).IsTrue();
    }

    [Test]
    public async Task CorruptUnpinnedPackageDoesNotHideAnUnrelatedCachedBuild()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
        }
        var beta = CachedPackagePath(200, 2, "beta", betaVersion);
        await File.WriteAllTextAsync(beta, "corrupt");
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var alpha = await offline.Client.GetAsync("/flat/alpha/index.json"))
        {
            await Assert.That(alpha.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(alpha.Headers.GetValues("X-127Cache-Status").Single()).IsEqualTo("degraded-partial");
        }
        using (var package = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion)))
            await Assert.That(package.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var missing = await offline.Client.GetAsync("/flat/beta/index.json"))
        {
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Assert.That(await File.ReadAllTextAsync(beta)).IsEqualTo("corrupt");
    }

    [Test]
    public async Task DigestlessOfflineReconstructionRejectsSidecarAndZipTamperingAndRecovers()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.UseDigestlessArtifacts(100);
        _github.UseDigestlessArtifacts(200);
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
        }
        var raw = Path.Combine(CacheDirectory, "artifacts", _github.PackagesArtifact(100).Id + ".zip");
        var sidecar = raw + ".sha256";
        var originalBytes = await File.ReadAllBytesAsync(raw);
        var originalHash = await File.ReadAllTextAsync(sidecar);
        var packageDirectory = Path.GetDirectoryName(CachedPackagePath(100, 1, "alpha", alphaVersion))!;
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        File.Delete(sidecar);
        var firstResponseFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var missingResponseFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repairedResponseFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponseFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaPath = PackageUrl("alpha", alphaVersion);
        // Correlate completions to requests: intervening 404s must not release a later file deletion.
        await using var offline = await StartAsync(onRequestCompleted: path =>
        {
            if (path == alphaPath + "?completion=first") firstResponseFinished.TrySetResult();
            else if (path == alphaPath + "?completion=missing") missingResponseFinished.TrySetResult();
            else if (path == alphaPath + "?completion=repaired") repairedResponseFinished.TrySetResult();
            else if (path == alphaPath + "?completion=second") secondResponseFinished.TrySetResult();
        });
        var catalog = offline.App.Services.GetRequiredService<PackageCatalog>();
        await catalog.WaitForStartupAsync(CancellationToken.None);
        using (var rewritten = await offline.Client.GetAsync(alphaPath + "?completion=first"))
            await Assert.That(rewritten.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await firstResponseFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            await catalog.WaitForBackgroundWorkAsync(timeout.Token);
        Directory.Delete(packageDirectory, recursive: true);
        using (var missingRecord = await offline.Client.GetAsync(alphaPath + "?completion=missing"))
            await Assert.That(missingRecord.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await missingResponseFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(secondResponseFinished.Task.IsCompleted).IsFalse();
        await Assert.That(File.Exists(sidecar)).IsFalse();
        await Assert.That(Directory.Exists(packageDirectory)).IsFalse();

        await File.WriteAllTextAsync(sidecar, "tampered-record");
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        using (var rejected = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion)))
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using (var healthy = await offline.Client.GetAsync(PackageUrl("beta", betaVersion)))
            await Assert.That(healthy.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await File.ReadAllTextAsync(sidecar)).IsEqualTo("tampered-record");
        await Assert.That(Directory.Exists(packageDirectory)).IsFalse();

        await File.WriteAllTextAsync(sidecar, originalHash);
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        using (var repaired = await offline.Client.GetAsync(alphaPath + "?completion=repaired"))
            await Assert.That(repaired.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await repairedResponseFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await File.WriteAllBytesAsync(raw, [.. originalBytes, 42]);
        using (var rewritten = await offline.Client.GetAsync(alphaPath + "?completion=second"))
            await Assert.That(rewritten.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await secondResponseFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            await catalog.WaitForBackgroundWorkAsync(timeout.Token);
        Directory.Delete(packageDirectory, recursive: true);
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        using (var rejected = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion)))
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await File.ReadAllTextAsync(sidecar)).IsEqualTo(originalHash);
        await Assert.That(Directory.Exists(packageDirectory)).IsFalse();
        await File.WriteAllBytesAsync(raw, originalBytes);
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        using (var repaired = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion)))
            await Assert.That(repaired.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
    }

    [Test]
    public async Task DotnetRestoreResolvesCachedPackageWhileDiscoveryIsOffline()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await RestoreAlphaAsync(offline, version, "single-consumer");
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
    }

    [Test]
    public async Task PreviouslyServedRunsRemainVisibleWhileTheirPullRequestIsOpen()
    {
        var old = _github.AddBuild(100, 1, "Alpha");
        var latest = _github.AddBuild(101, 1, "Alpha");
        _github.OpenPullRequests = [new(1)];
        _github.Runs = [old];
        string oldVersion;
        string latestVersion;
        await using (var online = await StartAsync())
        {
            oldVersion = await RetryVersionAsync(online.Client, "alpha");
            _github.Runs = [latest];
            await online.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            var versions = await VersionsAsync(online.Client, "alpha");
            await Assert.That(versions.Length).IsEqualTo(1);
            latestVersion = versions.Single(x => x != oldVersion);
            await Assert.That(latestVersion != oldVersion).IsTrue();
            using var history = JsonDocument.Parse(await File.ReadAllTextAsync(RunsPath));
            await Assert.That(history.RootElement.GetProperty("runs").GetArrayLength()).IsEqualTo(2);
            using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(SnapshotPath));
            await Assert.That(snapshot.RootElement.GetProperty("runs").GetArrayLength()).IsEqualTo(2);
        }

        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        await Assert.That(await VersionsAsync(offline.Client, "alpha")).IsEquivalentTo(new[] { oldVersion, latestVersion });
        using var oldPackage = await offline.Client.GetAsync(PackageUrl("alpha", oldVersion));
        await Assert.That(oldPackage.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var historyAfter = JsonDocument.Parse(await File.ReadAllTextAsync(RunsPath));
        await Assert.That(historyAfter.RootElement.GetProperty("runs").GetArrayLength()).IsEqualTo(2);
        _github.DiscoveryError = null;
        _github.OpenPullRequests = [];
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        using var closed = await offline.Client.GetAsync(PackageUrl("alpha", oldVersion));
        await Assert.That(closed.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task MatchingSnapshotPreservesOlderRunsWhenRunHistoryIsMissing()
    {
        var old = _github.AddBuild(100, 1, "Alpha");
        var latest = _github.AddBuild(101, 1, "Alpha");
        _github.OpenPullRequests = [new(1)];
        _github.Runs = [old];
        string[] expected;
        await using (var online = await StartAsync())
        {
            await RetryVersionAsync(online.Client, "alpha");
            _github.Runs = [latest];
            await online.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            expected = await VersionsAsync(online.Client, "alpha");
            await Assert.That(expected.Length).IsEqualTo(1);
        }

        File.Delete(RunsPath);
        _github.Runs = [latest];
        await using var restarted = await StartAsync();
        await restarted.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        await Assert.That(await VersionsAsync(restarted.Client, "alpha")).IsEquivalentTo(expected);
        using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(SnapshotPath));
        await Assert.That(snapshot.RootElement.GetProperty("runs").GetArrayLength()).IsEqualTo(2);
    }

    [Test]
    public async Task EmptySuccessfulSnapshotRemainsEmptyAfterOfflineRefresh()
    {
        _github.OpenPullRequests = [];
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var healthy = await GetJsonAsync(server.Client, "/query?prerelease=true&semVerLevel=2.0.0"))
            await Assert.That(healthy.RootElement.GetProperty("totalHits").GetInt32()).IsEqualTo(0);
        using var before = await GetJsonAsync(server.Client, "/health");
        var timestamp = before.RootElement.GetProperty("lastSuccessfulRefreshUtc").GetDateTimeOffset();
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        var refresh = await server.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(refresh.Succeeded).IsFalse();
        using var response = await server.Client.GetAsync("/v3/index.json");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var health = await GetJsonAsync(server.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That(health.RootElement.GetProperty("lastSuccessfulRefreshUtc").GetDateTimeOffset()).IsEqualTo(timestamp);
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("contained no builds");
    }

    [Test]
    public async Task HistoricalCacheWithoutSnapshotHonorsSelectionAndReportsUnknownMembership()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        var history = await File.ReadAllBytesAsync(RunsPath);
        var packagePath = CachedPackagePath(100, 1, "alpha", version);
        File.Delete(SnapshotPath);
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using (var offline = await StartAsync([1]))
        {
            await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
            using var response = await offline.Client.GetAsync("/flat/alpha/index.json");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Headers.GetValues("X-127Cache-Membership").Single()).IsEqualTo("unknown");
            using var search = await offline.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0");
            await Assert.That(search.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        await using (var excluded = await StartAsync([2]))
        {
            await excluded.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
            using var response = await excluded.Client.GetAsync("/v3/index.json");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using var index = await excluded.Client.GetAsync("/flat/alpha/index.json");
            await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Assert.That((await File.ReadAllBytesAsync(RunsPath)).SequenceEqual(history)).IsTrue();
        await Assert.That(File.Exists(packagePath)).IsTrue();
    }

    [Test]
    public async Task SnapshotFromDifferentSelectionIsNotServed()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        await using (var online = await StartAsync([1]))
            await RetryVersionAsync(online.Client, "alpha");
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var offline = await StartAsync([2]);
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var response = await offline.Client.GetAsync("/v3/index.json");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var index = await offline.Client.GetAsync("/flat/alpha/index.json");
        await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("different source or discovery configuration");
    }

    [Test]
    public async Task NewlyRequestedUncachedPinCannotProduceACompleteOfflineIndex()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var offline = await StartAsync(runIds: [200]);
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        foreach (var route in new[] { "/flat/alpha/index.json", "/registration/alpha/index.json" })
        {
            using var index = await offline.Client.GetAsync(route);
            await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        using var known = await offline.Client.GetAsync(PackageUrl("alpha", version));
        await Assert.That(known.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(known.Headers.GetValues("X-127Cache-Membership").Single()).IsEqualTo("unknown");
    }

    [Test]
    public async Task MetadataOnlySnapshotReturnsAnEmptyOfflineFeed()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        _github.BlockDownloadForArtifact = _github.VersionArtifact(100).Id;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.DownloadBlock = release;
        try
        {
            await using var online = await StartAsync();
            await _github.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { release.TrySetResult(); }
        var downloads = _github.DownloadCalls;
        var savedSnapshot = await File.ReadAllBytesAsync(SnapshotPath);
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var response = await offline.Client.GetAsync("/v3/index.json");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var missing = await offline.Client.GetAsync("/flat/alpha/index.json");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("snapshotBuilds").GetInt32()).IsEqualTo(1);
        await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That((await File.ReadAllBytesAsync(SnapshotPath)).SequenceEqual(savedSnapshot)).IsTrue();
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
    }

    [Test]
    public async Task UncachedBuildInSnapshotDoesNotHideAnotherCachedBuild()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
        }
        var betaDirectory = Path.GetDirectoryName(CachedPackagePath(200, 2, "beta", betaVersion))!;
        var retainedInventory = RetainedInventoryPath(200, 2);
        using (var saved = JsonDocument.Parse(await File.ReadAllTextAsync(retainedInventory)))
        {
            await Assert.That(saved.RootElement.GetProperty("schemaVersion").GetInt32()).IsEqualTo(1);
            await Assert.That(saved.RootElement.GetProperty("inventory").GetProperty("repository").GetString()).IsEqualTo("fixture/project");
            await Assert.That(saved.RootElement.GetProperty("inventory").GetProperty("workflow").GetString()).IsEqualTo("build.yml");
            await Assert.That(saved.RootElement.GetProperty("inventory").GetProperty("packages")[0].GetProperty("id").GetString()).IsEqualTo("Beta");
        }
        Directory.Delete(betaDirectory, recursive: true);
        File.Delete(Path.Combine(CacheDirectory, "artifacts", _github.PackagesArtifact(200).Id + ".zip"));
        var history = await File.ReadAllBytesAsync(RunsPath);
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var alphaIndex = await offline.Client.GetAsync("/flat/alpha/index.json"))
        {
            await Assert.That(alphaIndex.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(alphaIndex.Headers.GetValues("X-127Cache-Status").Single()).IsEqualTo("degraded-partial");
            using var json = JsonDocument.Parse(await alphaIndex.Content.ReadAsStringAsync());
            await Assert.That(json.RootElement.GetProperty("versions").EnumerateArray()
                .Select(element => element.GetString()!).ToArray()).IsEquivalentTo(new[] { alphaVersion });
        }
        using (var registration = await GetJsonAsync(offline.Client, "/registration/alpha/index.json"))
            await Assert.That(registration.RootElement.GetProperty("items")[0].GetProperty("items")[0]
                .GetProperty("catalogEntry").GetProperty("version").GetString()).IsEqualTo(alphaVersion);
        using (var alpha = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion)))
            await Assert.That(alpha.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var beta = await offline.Client.GetAsync("/flat/beta/index.json");
        await Assert.That(beta.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var search = await offline.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0");
        await Assert.That(search.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var searchResults = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        await Assert.That(searchResults.RootElement.GetProperty("totalHits").GetInt32()).IsEqualTo(1);
        await RestoreAlphaAsync(offline, alphaVersion, "mixed-consumer");
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("snapshotBuilds").GetInt32()).IsEqualTo(2);
        await Assert.That(health.RootElement.GetProperty("availableCachedBuilds").GetInt32()).IsEqualTo(1);
        await Assert.That(health.RootElement.GetProperty("unavailableBuilds").GetInt32()).IsEqualTo(1);
        await Assert.That((await File.ReadAllBytesAsync(RunsPath)).SequenceEqual(history)).IsTrue();
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
    }

    [Test]
    public async Task RecoverableFreshBuildFailureDoesNotHideAnotherBuild()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        _github.FailDownloadForArtifact = _github.PackagesArtifact(100).Id;
        _github.DownloadError = new JsonException("Synthetic package content failure.");

        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<PackageCatalog>()
            .WaitForStartupAsync(CancellationToken.None);

        using var failed = await server.Client.GetAsync("/flat/alpha/index.json");
        await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var successful = await server.Client.GetAsync("/flat/beta/index.json");
        await Assert.That(successful.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingOrTamperedRetainedInventoryCannotProveAnUnrelatedPackageIndex(bool tamper)
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha"), _github.AddBuild(200, 2, "Beta")];
        _github.OpenPullRequests = [new(1), new(2)];
        string alphaVersion;
        string betaVersion;
        await using (var online = await StartAsync())
        {
            alphaVersion = await RetryVersionAsync(online.Client, "alpha");
            betaVersion = await RetryVersionAsync(online.Client, "beta");
        }
        var retained = RetainedInventoryPath(200, 2);
        string? changed = null;
        if (tamper)
        {
            changed = (await File.ReadAllTextAsync(retained)).Replace("\"Beta\"", "\"Gamma\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(retained, changed);
        }
        else File.Delete(retained);
        Directory.Delete(Path.GetDirectoryName(CachedPackagePath(200, 2, "beta", betaVersion))!, recursive: true);
        File.Delete(Path.Combine(CacheDirectory, "artifacts", _github.PackagesArtifact(200).Id + ".zip"));
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        foreach (var route in new[] { "/flat/alpha/index.json", "/registration/alpha/index.json" })
        {
            using var index = await offline.Client.GetAsync(route);
            await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        using var known = await offline.Client.GetAsync(PackageUrl("alpha", alphaVersion));
        await Assert.That(known.StatusCode).IsEqualTo(HttpStatusCode.OK);
        if (tamper) await Assert.That(await File.ReadAllTextAsync(retained)).IsEqualTo(changed);
    }

    [Test]
    public async Task CorruptSnapshotIsNotReplacedOrReconstructedFromHistoryOffline()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        await using (var online = await StartAsync())
            await RetryVersionAsync(online.Client, "alpha");
        var history = await File.ReadAllBytesAsync(RunsPath);
        await File.WriteAllTextAsync(SnapshotPath, "{truncated");
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var response = await offline.Client.GetAsync("/v3/index.json");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("snapshot cannot be read");
        await Assert.That(await File.ReadAllTextAsync(SnapshotPath)).IsEqualTo("{truncated");
        await Assert.That((await File.ReadAllBytesAsync(RunsPath)).SequenceEqual(history)).IsTrue();
    }

    [Test]
    public async Task CorruptMetadataIsPreservedWhileCachedPackagesRemainAvailable()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        var catalogPath = Path.Combine(CacheDirectory, "catalog.json");
        var catalog = await File.ReadAllBytesAsync(catalogPath);
        var runs = await File.ReadAllBytesAsync(RunsPath);
        const string incompleteCatalog = """{"repository":"fixture/project","builds":[{"runId":100}]}""";
        await File.WriteAllTextAsync(catalogPath, incompleteCatalog);
        await File.WriteAllTextAsync(RunsPath, "{broken-runs");
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
        // A published package and degraded health can precede completion of the startup refresh.
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var health = await GetJsonAsync(offline.Client, "/health"))
            await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("original files were preserved");
        await Assert.That(await File.ReadAllTextAsync(catalogPath)).IsEqualTo(incompleteCatalog);
        await Assert.That(await File.ReadAllTextAsync(RunsPath)).IsEqualTo("{broken-runs");

        await File.WriteAllBytesAsync(catalogPath, catalog);
        await File.WriteAllBytesAsync(RunsPath, runs);
        _github.DiscoveryError = null;
        var refresh = await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(refresh.Succeeded).IsTrue();
        await Assert.That(refresh.Sources.Single().Coalesced).IsFalse();
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
        using var recovered = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(recovered.RootElement.GetProperty("status").GetString()).IsEqualTo("ok");
    }

    [Test]
    public async Task RefreshDuringCorruptMetadataStartupCoalescesWithFailedAttempt()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        var catalogPath = Path.Combine(CacheDirectory, "catalog.json");
        var catalogBytes = await File.ReadAllBytesAsync(catalogPath);
        var runsBytes = await File.ReadAllBytesAsync(RunsPath);
        await File.WriteAllTextAsync(catalogPath, """{"repository":"fixture/project","builds":[{"runId":100}]}""");
        await File.WriteAllTextAsync(RunsPath, "{broken-runs");

        var failureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFailure = new ManualResetEventSlim();
        SemaphoreSlim? discoveryGate = null;
        var gateHeld = false;
        // Suspend discovery before metadata validation so the forced refresh is registered before its failure is logged.
        await using var offline = await StartAsync(
            beforeStart: catalog =>
            {
                discoveryGate = (SemaphoreSlim)typeof(SourceCatalog).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(catalog.Sources.Single())!;
                discoveryGate.Wait();
                gateHeld = true;
            },
            onLog: message =>
            {
                if (!message.StartsWith("Catalog discovery failed:", StringComparison.Ordinal)) return;
                failureEntered.TrySetResult();
                if (!releaseFailure.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Test did not release the failed discovery.");
            });
        try
        {
            discoveryGate!.Release();
            gateHeld = false;
            await failureEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
            using (var health = await GetJsonAsync(offline.Client, "/health"))
                await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("original files were preserved");
            await File.WriteAllBytesAsync(catalogPath, catalogBytes);
            await File.WriteAllBytesAsync(RunsPath, runsBytes);

            var premature = offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            releaseFailure.Set();
            var failed = await premature;
            await Assert.That(failed.Succeeded).IsFalse();
            await Assert.That(failed.Sources.Single().Coalesced).IsTrue();
            await Assert.That(failed.Sources.Single().Error!).Contains("original files were preserved");
            using (var health = await GetJsonAsync(offline.Client, "/health"))
                await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");

            await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
            var recovery = await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
            await Assert.That(recovery.Succeeded).IsTrue();
            await Assert.That(recovery.Sources.Single().Coalesced).IsFalse();
            using var recovered = await GetJsonAsync(offline.Client, "/health");
            await Assert.That(recovered.RootElement.GetProperty("status").GetString()).IsEqualTo("ok");
            await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
        }
        finally
        {
            if (gateHeld) discoveryGate!.Release();
            releaseFailure.Set();
        }
    }

    [Test]
    public async Task PartialCacheServesPresentPackagesAndRecoversMissingOnes()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha", "Shared")];
        _github.OpenPullRequests = [new(1)];
        string version;
        byte[] alphaBytes;
        await using (var online = await StartAsync())
        {
            version = await RetryVersionAsync(online.Client, "alpha");
            alphaBytes = await online.Client.GetByteArrayAsync(PackageUrl("alpha", version));
        }
        var sharedPath = CachedPackagePath(100, 1, "shared", version);
        var inventory = Path.Combine(Path.GetDirectoryName(sharedPath)!, "packages.json");
        var inventoryBefore = await File.ReadAllBytesAsync(inventory);
        File.Delete(sharedPath);
        File.Delete(Path.Combine(CacheDirectory, "artifacts", _github.PackagesArtifact(100).Id + ".zip"));
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var index = await offline.Client.GetAsync("/v3/index.json"))
            await Assert.That(index.Headers.GetValues("X-127Cache-Status").Single()).IsEqualTo("degraded-partial");
        await Assert.That((await offline.Client.GetByteArrayAsync(PackageUrl("alpha", version))).SequenceEqual(alphaBytes)).IsTrue();
        using (var absent = await offline.Client.GetAsync("/flat/shared/index.json"))
            await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using (var search = await offline.Client.GetAsync("/query?prerelease=true&semVerLevel=2.0.0"))
        {
            using var results = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
            await Assert.That(results.RootElement.GetProperty("totalHits").GetInt32()).IsEqualTo(1);
        }
        using (var builds = await offline.Client.GetAsync("/builds"))
            await Assert.That(builds.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var health = await GetJsonAsync(offline.Client, "/health"))
        {
            await Assert.That(health.RootElement.GetProperty("unavailablePackages").GetInt32()).IsEqualTo(1);
            await Assert.That(health.RootElement.GetProperty("availableCachedBuilds").GetInt32()).IsEqualTo(1);
        }
        await Assert.That(_github.DownloadCalls).IsLessThanOrEqualTo(downloads + 1);
        await Assert.That((await File.ReadAllBytesAsync(inventory)).SequenceEqual(inventoryBefore)).IsTrue();

        _github.DiscoveryError = null;
        _github.FailDownloads = false;
        await offline.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        await Assert.That(await SingleVersionAsync(offline.Client, "shared")).IsEqualTo(version);
        await Assert.That(File.Exists(sharedPath)).IsTrue();
        await Assert.That((await offline.Client.GetByteArrayAsync(PackageUrl("alpha", version))).SequenceEqual(alphaBytes)).IsTrue();
        using var recovered = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(recovered.RootElement.GetProperty("status").GetString()).IsEqualTo("ok");
    }

    [Test]
    public async Task OfflineRepairUsesCachedRawArtifactWithoutOverwritingPresentFiles()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha", "Shared")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        var alphaPath = CachedPackagePath(100, 1, "alpha", version);
        var sharedPath = CachedPackagePath(100, 1, "shared", version);
        var alphaBefore = await File.ReadAllBytesAsync(alphaPath);
        File.Delete(sharedPath);
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        await Assert.That(await SingleVersionAsync(offline.Client, "shared")).IsEqualTo(version);
        await Assert.That(File.Exists(sharedPath)).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(alphaPath)).SequenceEqual(alphaBefore)).IsTrue();
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("unavailablePackages").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    public async Task ReadableNuspecDoesNotMakeCorruptPayloadHealthy(bool offline)
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        var path = CachedPackagePath(100, 1, "alpha", version);
        var original = await File.ReadAllBytesAsync(path);
        var corrupt = CorruptCompressedEntry(original, "lib/net8.0/payload.txt");
        await File.WriteAllBytesAsync(path, corrupt);
        using (var reader = new PackageArchiveReader(path))
            await Assert.That(reader.GetIdentity().Version.ToNormalizedString()).IsEqualTo(version);
        using (var archive = ZipFile.OpenRead(path))
        {
            var entry = archive.GetEntry("lib/net8.0/payload.txt")!;
            using var content = new MemoryStream();
            using (var input = entry.Open()) await input.CopyToAsync(content);
            await Assert.That(Crc32(content.ToArray())).IsNotEqualTo(entry.Crc32);
        }

        var downloads = _github.DownloadCalls;
        if (offline)
        {
            _github.DiscoveryError = new IOException("Synthetic offline failure.");
            _github.FailDownloads = true;
        }
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using (var response = await server.Client.GetAsync(PackageUrl("alpha", version)))
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        using (var index = await server.Client.GetAsync("/flat/alpha/index.json"))
            await Assert.That(index.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using (var health = await GetJsonAsync(server.Client, "/health"))
            await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That((await File.ReadAllBytesAsync(path)).SequenceEqual(corrupt)).IsTrue();

        File.Delete(path);
        await server.App.Services.GetRequiredService<IManagementService>().RefreshAsync();
        var recoveredVersion = await RetryVersionAsync(server.Client, "alpha");
        await Assert.That(recoveredVersion).IsEqualTo(version);
        var repaired = await server.Client.GetByteArrayAsync(PackageUrl("alpha", version));
        using (var archive = new ZipArchive(new MemoryStream(repaired), ZipArchiveMode.Read))
        {
            var entry = archive.GetEntry("lib/net8.0/payload.txt")!;
            using var content = new MemoryStream();
            using (var input = entry.Open()) await input.CopyToAsync(content);
            await Assert.That(Encoding.UTF8.GetString(content.ToArray())).IsEqualTo("payload-Alpha");
            await Assert.That(Crc32(content.ToArray())).IsEqualTo(entry.Crc32);
        }
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
    }

    [Test]
    public async Task PackagesRemainResolvableWhenBuildVersionMetadataIsMissing()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        File.Delete(Path.Combine(CacheDirectory, "catalog.json"));
        File.Delete(Path.Combine(CacheDirectory, "artifacts", _github.VersionArtifact(100).Id + ".zip"));
        var downloads = _github.DownloadCalls;
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var package = await offline.Client.GetAsync(PackageUrl("alpha", version));
        await Assert.That(package.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var reader = new PackageArchiveReader(new MemoryStream(await package.Content.ReadAsByteArrayAsync()));
        await Assert.That(reader.GetIdentity().Version.ToNormalizedString()).IsEqualTo(version);
        using var builds = await offline.Client.GetAsync("/builds");
        await Assert.That(builds.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var listedBuilds = JsonDocument.Parse(await builds.Content.ReadAsStringAsync());
        await Assert.That(listedBuilds.RootElement.GetArrayLength()).IsEqualTo(0);
        using var health = await GetJsonAsync(offline.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("unavailableBuildMetadata").GetInt32()).IsEqualTo(1);
        await Assert.That(_github.DownloadCalls).IsEqualTo(downloads);
    }

    [Test]
    public async Task ExpiredArtifactsAlreadyOnDiskRemainUsableOffline()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        _github.ExpiredRuns.Add(100);
        var artifacts = Path.Combine(CacheDirectory, "artifacts");
        Directory.CreateDirectory(artifacts);
        foreach (var artifact in new[] { _github.VersionArtifact(100), _github.PackagesArtifact(100) })
            File.Copy(_github.ArtifactFile(artifact.Id), Path.Combine(artifacts, artifact.Id + ".zip"));
        string version;
        await using (var online = await StartAsync())
            version = await RetryVersionAsync(online.Client, "alpha");
        Directory.Delete(Path.Combine(CacheDirectory, "packages"), recursive: true);
        File.Delete(Path.Combine(CacheDirectory, "catalog.json"));
        _github.DiscoveryError = new IOException("Synthetic offline failure.");
        _github.FailDownloads = true;
        await using var offline = await StartAsync();
        await offline.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        await Assert.That(await SingleVersionAsync(offline.Client, "alpha")).IsEqualTo(version);
        await Assert.That(_github.DownloadCalls).IsEqualTo(0);
    }

    [Test]
    public async Task PinnedExpiredArtifactWithoutCacheReportsHealthFailure()
    {
        _github.Runs = [_github.AddBuild(100, 1, "Alpha")];
        _github.OpenPullRequests = [new(1)];
        _github.ExpiredRuns.Add(100);
        await using var server = await StartAsync(runIds: [100]);
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var response = await server.Client.GetAsync("/v3/index.json");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var health = await GetJsonAsync(server.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("expired artifacts");
        await Assert.That(File.Exists(SnapshotPath)).IsFalse();
        await Assert.That(_github.DownloadCalls).IsEqualTo(0);
    }

    [Test]
    public async Task MissingAndUnauthenticatedGhErrorsAreActionableAndRedacted()
    {
        const string marker = "synthetic-sensitive-marker";
        _github.DiscoveryError = new Win32Exception(2, marker);
        await using (var missing = await StartAsync())
        {
            await missing.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
            using var response = await missing.Client.GetAsync("/v3/index.json");
            var body = await response.Content.ReadAsStringAsync();
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(body.Contains(marker, StringComparison.Ordinal)).IsFalse();
            using var missingHealth = await GetJsonAsync(missing.Client, "/health");
            var error = missingHealth.RootElement.GetProperty("error").GetString()!;
            await Assert.That(error).Contains("Install");
            await Assert.That(error).Contains("gh auth login");
            await Assert.That(error.Contains(marker, StringComparison.Ordinal)).IsFalse();
            await Assert.That(missing.Logs.Messages.Any(x => x.Contains(marker, StringComparison.Ordinal))).IsFalse();
        }
        _github.DiscoveryError = new IOException("GitHub CLI failed (4): " + marker);
        await using var unauthenticated = await StartAsync();
        await unauthenticated.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var denied = await unauthenticated.Client.GetAsync("/v3/index.json");
        var deniedBody = await denied.Content.ReadAsStringAsync();
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(deniedBody.Contains(marker, StringComparison.Ordinal)).IsFalse();
        using var health = await GetJsonAsync(unauthenticated.Client, "/health");
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("gh auth login");
        await Assert.That(health.RootElement.GetProperty("error").GetString()!).Contains("gh auth status");
        await Assert.That(health.RootElement.ToString().Contains(marker, StringComparison.Ordinal)).IsFalse();
        await Assert.That(unauthenticated.Logs.Messages.Any(x => x.Contains(marker, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task UpstreamDiscoveryExceptionsCannotInjectDiagnosticText()
    {
        const string marker = "synthetic-sensitive-marker";
        _github.DiscoveryError = new DiscoveryUnavailableException(marker);
        await using var server = await StartAsync();
        await server.App.Services.GetRequiredService<PackageCatalog>().WaitForStartupAsync(CancellationToken.None);
        using var response = await server.Client.GetAsync("/v3/index.json");
        var body = await response.Content.ReadAsStringAsync();
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body.Contains(marker, StringComparison.Ordinal)).IsFalse();
        using var health = await GetJsonAsync(server.Client, "/health");
        await Assert.That(health.RootElement.ToString().Contains(marker, StringComparison.Ordinal)).IsFalse();
        await Assert.That(server.Logs.Messages.Any(x => x.Contains(marker, StringComparison.Ordinal))).IsFalse();
    }

    private async Task<TestServer> StartAsync(int[]? pullRequests = null, long[]? runIds = null,
        int runLimit = 100, string workflow = "build.yml", string repository = "fixture/project",
        Action<string>? onRequestCompleted = null, TimeProvider? timeProvider = null,
        Action<PackageCatalog>? beforeStart = null, Action<string>? onLog = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            ContentRootPath = _directory,
            EnvironmentName = "Production"
        });
        var settings = new Dictionary<string, string?>
        {
            ["Urls"] = "http://127.0.0.1:0",
            ["Proxy:BaseUrl"] = "http://127.0.0.1:1",
            ["Proxy:CacheDirectory"] = RootCacheDirectory,
            ["Proxy:Repository"] = repository,
            ["Proxy:Workflow"] = workflow,
        };
        builder.Configuration.AddInMemoryCollection(settings);
        var logs = new CaptureLogs(onLog);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddProxy(builder.Configuration);
        builder.Services.AddSingleton<IGitHubClient>(_github);
        var app = builder.Build();
        var proxyOptions = app.Services.GetRequiredService<IOptions<ProxyOptions>>().Value;
        if (timeProvider is not null) proxyOptions.TimeProvider = timeProvider;
        if (pullRequests is not null) proxyOptions.PullRequests = pullRequests;
        if (runIds is not null) proxyOptions.RunIds = runIds;
        var requests = new ConcurrentQueue<string>();
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "";
            requests.Enqueue(path);
            try { await next(context); }
            finally { onRequestCompleted?.Invoke(path + context.Request.QueryString); }
        });
        app.UseExceptionHandler();
        app.MapProxy();
        try
        {
            beforeStart?.Invoke(app.Services.GetRequiredService<PackageCatalog>());
            await app.StartAsync();
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            var address = addresses.Single();
            app.Services.GetRequiredService<IOptions<ProxyOptions>>().Value.BaseUrl = address;
            var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
            Catalogs.Add(client, app.Services.GetRequiredService<PackageCatalog>());
            return new TestServer(app, client, logs, requests);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static void ExpireDiscovery(TestServer server) =>
        ((MemoryCache)server.App.Services.GetRequiredService<IMemoryCache>()).Compact(1);

    private async Task RestoreAlphaAsync(TestServer server, string version, string directoryName)
    {
        var consumer = Path.Combine(_directory, directoryName);
        Directory.CreateDirectory(consumer);
        var project = Path.Combine(consumer, "consumer.csproj");
        var config = Path.Combine(consumer, "NuGet.config");
        var packages = Path.Combine(consumer, "packages");
        await File.WriteAllTextAsync(project, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageReference Include="Alpha" Version="[{{version}},)" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(config, $$"""
            <configuration><packageSources><clear />
              <add key="offline" value="{{server.Client.BaseAddress}}v3/index.json" allowInsecureConnections="true" />
            </packageSources></configuration>
            """);
        var runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
        var dotnetRoot = Directory.GetParent(runtime)!.Parent!.Parent!.FullName;
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
            WorkingDirectory = consumer,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "restore", project, "--configfile", config, "--packages", packages, "--no-cache", "--verbosity", "quiet" })
            start.ArgumentList.Add(argument);
        start.Environment["TEMP"] = consumer;
        start.Environment["TMP"] = consumer;
        start.Environment["TMPDIR"] = consumer;
        start.Environment["DOTNET_CLI_HOME"] = consumer;
        // Without this, the SDK appends <DOTNET_CLI_HOME>\.dotnet\tools to the real user PATH.
        start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(consumer, "http-cache");
        start.Environment["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(consumer, "plugins-cache");
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        server.Requests.Clear();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet restore did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Offline dotnet restore failed: " + await output + await error);
        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(consumer, "obj", "project.assets.json")));
        await Assert.That(assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Any(property => property.Name.Equals("Alpha/" + version, StringComparison.OrdinalIgnoreCase))).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(packages, "alpha", version, "lib", "net8.0", "payload.txt")))
            .IsEqualTo("payload-Alpha");
        await Assert.That(server.Requests.Any(path => path.Equals("/flat/alpha/index.json", StringComparison.OrdinalIgnoreCase))).IsTrue();
        await Assert.That(server.Requests.Any(path => path.Equals(PackageUrl("alpha", version), StringComparison.OrdinalIgnoreCase))).IsTrue();
    }

    private async Task WaitForDiscoveryAsync(int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_github.DiscoveryCalls < expected && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        if (_github.DiscoveryCalls < expected) throw new TimeoutException("The background discovery did not start.");
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path) =>
        JsonDocument.Parse(await client.GetStringAsync(path));

    private static async Task<string> SingleVersionAsync(HttpClient client, string id)
    {
        var versions = await VersionsAsync(client, id);
        await Assert.That(versions.Length).IsEqualTo(1);
        return versions[0];
    }

    private static async Task<string[]> VersionsAsync(HttpClient client, string id)
    {
        using var json = await GetJsonAsync(client, $"/flat/{id}/index.json");
        return json.RootElement.GetProperty("versions").EnumerateArray().Select(x => x.GetString()!).ToArray();
    }

    private static async Task<string> RetryVersionAsync(HttpClient client, string id)
    {
        var versions = await RetryVersionsAsync(client, id);
        await Assert.That(versions.Length).IsEqualTo(1);
        return versions[0];
    }

    private static async Task<string[]> RetryVersionsAsync(HttpClient client, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Catalogs.GetValue(client, _ => throw new InvalidOperationException("Unknown test client."))
            .WaitForStartupAsync(timeout.Token);
        return await VersionsAsync(client, id);
    }

    private static async Task WaitForHealthErrorAsync(HttpClient client, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            using var health = await GetJsonAsync(client, "/health");
            if (health.RootElement.GetProperty("error").ValueKind == JsonValueKind.String
                && health.RootElement.GetProperty("error").GetString()!.Contains(expected, StringComparison.Ordinal))
                return;
            using var response = await client.GetAsync("/v3/index.json");
            await Task.Delay(20);
        }
        throw new TimeoutException("The catalog health did not report the expected discovery error.");
    }

    private static async Task RetryUntilHealthyAsync(HttpClient client, bool validateContent = false)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var lastIndex = "not requested";
        var lastProbe = "not requested";
        var lastHealth = "not returned";
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync("/v3/index.json");
            lastIndex = response.StatusCode.ToString();
            if (validateContent)
            {
                using var probe = await client.GetAsync("/flat/recovery-probe/index.json");
                lastProbe = probe.StatusCode.ToString();
            }
            using var health = await GetJsonAsync(client, "/health");
            lastHealth = health.RootElement.ToString();
            if (health.RootElement.GetProperty("status").GetString() == "ok") return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Discovery did not recover. Index: {lastIndex}; content: {lastProbe}; health: {lastHealth}");
    }

    private static async Task RetryUntilMembershipAsync(HttpClient client, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync("/v3/index.json");
            using var health = await GetJsonAsync(client, "/health");
            if (health.RootElement.GetProperty("membership").GetString() == expected) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Discovery did not establish the expected membership.");
    }

    private static string PackageUrl(string id, string version) => $"/flat/{id}/{version}/{id}.{version}.nupkg";

    private static byte[] CorruptCompressedEntry(byte[] original, string name)
    {
        using var originalArchive = new ZipArchive(new MemoryStream(original), ZipArchiveMode.Read);
        var originalEntry = originalArchive.GetEntry(name)!;
        using var originalContent = new MemoryStream();
        using (var input = originalEntry.Open()) input.CopyTo(originalContent);
        if (Crc32(originalContent.ToArray()) != originalEntry.Crc32)
            throw new InvalidDataException("The original test payload already has a bad CRC.");

        for (var header = 0; header <= original.Length - 30; header++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(header, 4)) != 0x04034b50) continue;
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(header + 26, 2));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(header + 28, 2));
            var data = header + 30 + nameLength + extraLength;
            if (data > original.Length || header + 30 + nameLength > original.Length
                || Encoding.UTF8.GetString(original, header + 30, nameLength) != name) continue;
            for (var offset = data; offset < data + originalEntry.CompressedLength && offset < original.Length; offset++)
            {
                for (var bit = 0; bit < 8; bit++)
                {
                    var candidate = original.ToArray();
                    candidate[offset] ^= (byte)(1 << bit);
                    try
                    {
                        using var archive = new ZipArchive(new MemoryStream(candidate), ZipArchiveMode.Read);
                        var entry = archive.GetEntry(name)!;
                        using var changed = new MemoryStream();
                        using (var input = entry.Open()) input.CopyTo(changed);
                        if (!changed.ToArray().SequenceEqual(originalContent.ToArray())
                            && Crc32(changed.ToArray()) != entry.Crc32)
                            return candidate;
                    }
                    catch (InvalidDataException)
                    {
                    }
                }
            }
        }
        throw new InvalidOperationException("Could not create a readable compressed payload with a CRC mismatch.");
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0u);
        }
        return ~crc;
    }

    private string CachedPackagePath(long runId, int pullRequest, string id, string version) =>
        Path.Combine(CacheDirectory, "packages", "discovered", $"v{CacheSchema.Version}", $"{pullRequest}.{runId}.1.{_github.PackagesArtifact(runId).Id}",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id.ToLowerInvariant()))) + ".nupkg");

    private string RetainedInventoryPath(long runId, int pullRequest) =>
        Path.Combine(CacheDirectory, "inventories", $"{pullRequest}.{runId}.1.{_github.PackagesArtifact(runId).Id}.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private sealed record TestServer(WebApplication App, HttpClient Client, CaptureLogs Logs,
        ConcurrentQueue<string> Requests) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class CaptureLogs(Action<string>? onLog = null) : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Sink(Messages, onLog);
        public void Dispose() { }

        private sealed class Sink(ConcurrentQueue<string> messages, Action<string>? onLog) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                messages.Enqueue(message);
                onLog?.Invoke(message);
                if (exception is not null) messages.Enqueue(exception.ToString());
            }
        }
    }
}
