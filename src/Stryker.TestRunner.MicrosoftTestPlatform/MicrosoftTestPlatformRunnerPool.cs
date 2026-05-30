using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.Testing;
using Stryker.TestRunner.MicrosoftTestPlatform.Models;
using Stryker.TestRunner.Results;
using Stryker.TestRunner.Tests;
using Stryker.Utilities.Logging;
using static Stryker.Abstractions.Testing.ITestRunner;

namespace Stryker.TestRunner.MicrosoftTestPlatform;

/// <summary>
/// Manages a pool of MicrosoftTestPlatformRunner instances to enable parallel mutation testing
/// with isolated environment variables per runner.
/// </summary>
public sealed class MicrosoftTestPlatformRunnerPool : ITestRunner
{
    private readonly SemaphoreSlim _runnerAvailable;
    private readonly ConcurrentBag<SingleMicrosoftTestPlatformRunner> _availableRunners = new();
    private readonly ILogger _logger;
    private readonly int _countOfRunners;
    private readonly TestSet _testSet = new();
    private readonly Dictionary<string, List<TestNode>> _testsByAssembly = new();
    private readonly Dictionary<string, MtpTestDescription> _testDescriptions = new();
    private readonly object _discoveryLock = new();
    private readonly ISingleRunnerFactory _runnerFactory;
    private readonly IStrykerOptions _options;

    public IEnumerable<SingleMicrosoftTestPlatformRunner> Runners => _availableRunners;

    public MicrosoftTestPlatformRunnerPool(IStrykerOptions options, ILogger? logger = null, ISingleRunnerFactory? runnerFactory = null)
    {
        _logger = logger ?? ApplicationLogging.LoggerFactory.CreateLogger<MicrosoftTestPlatformRunnerPool>();
        _options = options;
        _countOfRunners = Math.Max(1, options.Concurrency);
        _runnerFactory = runnerFactory ?? new DefaultRunnerFactory();
        _runnerAvailable = new SemaphoreSlim(0, _countOfRunners);
        _logger.LogWarning("The Microsoft Test Platform testrunner is currently in preview. Results should be verified since this feature is still being tested.");

        Initialize();
    }

    public void ResetTestProcesses()
    {
        _logger.LogDebug("Resetting all test server processes in the pool");
        var tasks = _availableRunners.Select(runner => runner.ResetServerAsync());
        Task.WhenAll(tasks).Wait();
        _logger.LogDebug("All test server processes have been reset");
    }

    private void Initialize()
    {
        // Create and initialize all runners in parallel to speed up startup time
        Parallel.For(0, _countOfRunners, (int i, ParallelLoopState _) =>
        {
            var runner = _runnerFactory.CreateRunner(
                i,
                _testsByAssembly,
                _testDescriptions,
                _testSet,
                _discoveryLock,
                _logger,
                _options);
            _availableRunners.Add(runner);
            _runnerAvailable.Release();
        });
    }

    public async Task<bool> DiscoverTestsAsync(string assembly)
    {
        if (string.IsNullOrEmpty(assembly) || !File.Exists(assembly))
        {
            return false;
        }

        return await RunThisAsync(runner => runner.DiscoverTestsAsync(assembly)).ConfigureAwait(false);
    }

    public ITestSet GetTests(IProjectAndTests project) => _testSet;

    public async Task<ITestRunResult> InitialTestAsync(IProjectAndTests project)
    {
        var assemblies = project.GetTestAssemblies();
        ArgumentNullException.ThrowIfNull(assemblies);
        if (assemblies.Count == 0)
        {
            return new TestRunResult(false, "No test assemblies found");
        }

        var results = await RunThisAsync(runner => runner.InitialTestAsync(project)).ConfigureAwait(false);

        // reset all test processes after the initial test run
        ResetTestProcesses();

        return results;
    }

    // Number of tests whose coverage is captured per server restart. Restarting the test host (to
    // flush MutantControl's coverage on ProcessExit) dominates capture cost, so batching turns N
    // restarts into ceil(N / CoverageBatchSize) — the difference between an impractical ~1000 restarts
    // and ~20 on a large suite. Larger batches capture faster but attribute coverage more coarsely
    // (each mutant then runs against more tests during mutation testing), so this is a balance. A batch
    // of 1 reproduces exact per-test coverage.
    private const int CoverageBatchSize = 50;

    public IEnumerable<ICoverageRunResult> CaptureCoverage(IProjectAndTests project)
    {
        if (_options.OptimizationMode.HasFlag(OptimizationModes.CoverageBasedTest))
        {
            return CaptureCoverageTestByTest();
        }

        return CaptureCoverageInOneGo(project);
    }

    private IEnumerable<ICoverageRunResult> CaptureCoverageInOneGo(IProjectAndTests project)
    {
        _logger.LogInformation("Starting aggregate coverage capture for MTP runner");

        foreach (var runner in _availableRunners)
        {
            runner.SetCoverageMode(true);
        }

        try
        {
            var testResult = RunThisAsync(runner => runner.InitialTestAsync(project)).GetAwaiter().GetResult();

            if (testResult.FailingTests.IsEveryTest)
            {
                _logger.LogWarning("Coverage test run failed: {Message}", testResult.ResultMessage);
            }

            ResetTestProcesses();

            var allCoveredMutants = new HashSet<int>();
            var allStaticMutants = new HashSet<int>();

            foreach (var runner in _availableRunners)
            {
                var (coveredMutants, staticMutants) = runner.ReadCoverageData();
                foreach (var mutantId in coveredMutants)
                {
                    allCoveredMutants.Add(mutantId);
                }
                foreach (var mutantId in staticMutants)
                {
                    allStaticMutants.Add(mutantId);
                }
            }

            _logger.LogInformation("Aggregate coverage capture complete: {CoveredCount} mutations covered, {StaticCount} static mutations",
                allCoveredMutants.Count, allStaticMutants.Count);

            return _testDescriptions.Values.Select(testDescription =>
                CoverageRunResult.Create(
                    testDescription.Id,
                    CoverageConfidence.Normal,
                    allCoveredMutants,
                    allStaticMutants,
                    []));
        }
        finally
        {
            foreach (var runner in _availableRunners)
            {
                runner.SetCoverageMode(false);
            }
        }
    }

    private IEnumerable<ICoverageRunResult> CaptureCoverageTestByTest()
    {
        _logger.LogInformation("Starting per-test coverage capture for MTP runner");

        foreach (var runner in _availableRunners)
        {
            runner.SetCoverageMode(true);
        }

        try
        {
            // perTestInIsolation (the CaptureCoveragePerTest flag) captures each test exactly in its own
            // server lifecycle, trading speed for accuracy; plain perTest batches for speed. A batch's
            // coverage is attributed to all its tests, so batches > 1 are a coarse (but safe)
            // over-approximation and must not carry Exact confidence.
            var isolated = _options.OptimizationMode.HasFlag(OptimizationModes.CaptureCoveragePerTest);
            var batchSize = isolated ? 1 : CoverageBatchSize;
            var confidence = isolated ? CoverageConfidence.Exact : CoverageConfidence.Normal;

            var batches = new List<(string Assembly, List<TestNode> Tests, List<string> TestIds)>();
            var testCount = 0;
            foreach (var (assembly, tests) in _testsByAssembly)
            {
                var batchTests = new List<TestNode>();
                var batchIds = new List<string>();
                foreach (var test in tests)
                {
                    if (!_testDescriptions.TryGetValue(test.Uid, out var desc))
                    {
                        continue;
                    }

                    batchTests.Add(test);
                    batchIds.Add(desc.Id);
                    testCount++;

                    if (batchTests.Count >= batchSize)
                    {
                        batches.Add((assembly, batchTests, batchIds));
                        batchTests = new List<TestNode>();
                        batchIds = new List<string>();
                    }
                }

                if (batchTests.Count > 0)
                {
                    batches.Add((assembly, batchTests, batchIds));
                }
            }

            _logger.LogInformation(
                "Capturing per-test coverage for {TestCount} tests in {BatchCount} batches (size {BatchSize}) across {AssemblyCount} assemblies",
                testCount, batches.Count, batchSize, _testsByAssembly.Count);

            var results = new ConcurrentBag<ICoverageRunResult>();

            Parallel.ForEach(batches,
                new ParallelOptions { MaxDegreeOfParallelism = _countOfRunners },
                batch =>
                {
                    var batchResults = RunThisAsync(async runner =>
                        await runner.RunTestBatchForCoverageAsync(
                            batch.Assembly, batch.Tests, batch.TestIds, confidence)
                            .ConfigureAwait(false))
                        .GetAwaiter().GetResult();

                    foreach (var result in batchResults)
                    {
                        results.Add(result);
                    }
                });

            _logger.LogInformation(
                "Per-test coverage capture complete: {TestCount} tests captured in {BatchCount} batches",
                results.Count, batches.Count);

            return results;
        }
        finally
        {
            foreach (var runner in _availableRunners)
            {
                runner.SetCoverageMode(false);
            }
        }
    }

    public async Task<ITestRunResult> TestMultipleMutantsAsync(
        IProjectAndTests project,
        ITimeoutValueCalculator? timeoutCalc,
        IReadOnlyList<IMutant> mutants,
        TestUpdateHandler? update)
    {
        var assemblies = project.GetTestAssemblies();
        ArgumentNullException.ThrowIfNull(assemblies);
        if (assemblies.Count == 0)
        {
            return new TestRunResult(false, "No test assemblies found");
        }

        return await RunThisAsync(runner => runner.TestMultipleMutantsAsync(project, timeoutCalc, mutants, update)).ConfigureAwait(false);
    }

    private async Task<T> RunThisAsync<T>(Func<SingleMicrosoftTestPlatformRunner, Task<T>> task)
    {
        const int maxWaitTimeSeconds = 300;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(maxWaitTimeSeconds));

        // Single CTS shared across retries so the timeout is a hard upper bound
        while (true)
        {
            try
            {
                await _runnerAvailable.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Timed out waiting for an available test runner after {maxWaitTimeSeconds} seconds. Available runners: {_availableRunners.Count}, Total runners: {_countOfRunners}");
            }

            if (!_availableRunners.TryTake(out var runner))
            {
                _runnerAvailable.Release();
                continue;
            }

            try
            {
                return await task(runner).ConfigureAwait(false);
            }
            finally
            {
                _availableRunners.Add(runner);
                _runnerAvailable.Release();
            }
        }
    }

    public void Dispose()
    {
        foreach (var runner in _availableRunners)
        {
            runner.Dispose();
        }
        _runnerAvailable.Dispose();
    }
}

