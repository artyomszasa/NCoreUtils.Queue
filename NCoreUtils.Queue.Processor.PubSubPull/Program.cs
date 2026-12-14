using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NCoreUtils;
using NCoreUtils.Google;
using NCoreUtils.Google.Cloud.Monitoring;
using NCoreUtils.Google.Cloud.PubSub;
using NCoreUtils.Images;
using NCoreUtils.Logging;
using NCoreUtils.Queue;

internal class Program
{
    /// <summary>
    /// Maximum number of messages requested by a single pull.
    /// </summary>
    private const int MaxPullCount = 12;

    /// <summary>
    /// Delay after a failed pull. Fixed value: Pub/Sub is expected to recover quickly.
    /// </summary>
    private static readonly TimeSpan PullRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Checks whether the exception has been caused by insufficient memory. Exceptions are checked recursively as e.g.
    /// logging wraps exceptions thrown by the providers into <see cref="AggregateException" />.
    /// </summary>
    private static bool IsCausedByInsufficientMemory(Exception? exn)
    {
        switch (exn)
        {
            case null:
                return false;
            case OutOfMemoryException:
                return true;
            case AggregateException aggregate:
                // NOTE: no enumerator/LINQ, allocations should be avoided when memory is insufficient
                var inner = aggregate.InnerExceptions;
                for (var i = 0; i < inner.Count; ++i)
                {
                    if (IsCausedByInsufficientMemory(inner[i]))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return IsCausedByInsufficientMemory(exn.InnerException);
        }
    }

    /// <summary>
    /// Runs the worker and terminates the process if it dies: all expected errors are handled by the worker itself, so
    /// any exception means that the worker is gone while the process would keep running (and pulling messages).
    /// </summary>
    private static async Task RunWorkerAsync(
        SubscriberClient worker,
        CancellationToken queueCancellationToken,
        CancellationToken processingCancellationToken)
    {
        try
        {
            await worker.ProcessAsync(queueCancellationToken, processingCancellationToken).ConfigureAwait(false);
        }
        catch (Exception exn)
        {
            Environment.FailFast(
                IsCausedByInsufficientMemory(exn)
                    ? "Message worker has died due to insufficient memory."
                    : "Message worker has died.",
                exn
            );
        }
    }

    private static async Task Main(string[] args)
    {
        const string ImagesHttp = "images";
        const string VideosHttp = "videos";

        var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        using var _ = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cancellation.Cancel();
        });

        var configuration = new ConfigurationBuilder()
            .SetBasePath(Environment.CurrentDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile("secrets/appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        var googleCredentials = await ServiceAccountCredentialData.ReadDefaultAsync(CancellationToken.None);

        // CONFIGURE ***************************************************************************************************
        const string GoogleHttp = nameof(GoogleHttp);
        using var services = new ServiceCollection()
            // LOGGING
            .AddLogging(b => b
                .ClearProviders()
                .AddConfiguration(configuration.GetSection("Logging"))
                .AddGoogleFluentd(projectId: configuration["Google:ProjectId"])
            )
            // HTTP CLIENT CONFIGURATIONS
            .AddImagesHttp(ImagesHttp)
            .AddVideosHttp(VideosHttp)
            .AddGoogleHttp(googleCredentials, GoogleHttp)
            // GOOGLE (STORAGE)
            .AddConfiguredGoogleCloudStorageUtils(GoogleHttp)
            // GOOGLE (PUB/SUB)
            .AddConfiguredGoogleCloudPubSubClient(GoogleHttp)
            // GOOGLE (MONITORING)
            .AddConfiguredGoogleCloudMonitoringClient(GoogleHttp)
            // Resources
            .AddCompositeResourceFactory(o => o
                .AddFileSystemResourceFactory()
                .AddGoogleCloudStorageResourceFactory(passthrough: false)
            )
            // Images client
            .AddImageResizerClient(
                endpoint: configuration.GetRequiredValue("Endpoints:Images"),
                allowInlineData: false,
                cacheCapabilities: true,
                httpClient: ImagesHttp
            )
            // Videos client
            .AddVideoResizerClient(endpoint: configuration.GetRequiredValue("Endpoints:Videos"),
                allowInlineData: false,
                cacheCapabilities: true,
                httpClient: VideosHttp)
            // Processor implementation
            .AddSingleton<MediaEntryProcessor>()
            .BuildServiceProvider(true);

        var projectId = configuration.GetRequiredValue("Google:ProjectId");
        var subscriptionId = configuration.GetRequiredValue("Google:SubscriptionId");
        var pubSubClient = services.GetRequiredService<IPubSubV1Api>();
        var processor = services.GetRequiredService<MediaEntryProcessor>();
        var logger = services.GetRequiredService<ILogger<SubscriberClient>>();

        // METRICS *****************************************************************************************************
        var monitoredResource = await ScheduledHeapMetricsDispatcher.FetchCurrentResourceDataAsync(
            httpClientFactory: services.GetRequiredService<IHttpClientFactory>(),
            cancellationToken: cancellation.Token
        );
        var metricsTask = new ScheduledHeapMetricsDispatcher(
            logger: services.GetRequiredService<ILogger<ScheduledHeapMetricsDispatcher>>(),
            api: services.GetRequiredService<IMonitoringV3Api>(),
            projectId: projectId,
            resource: monitoredResource,
            delay: TimeSpan.FromSeconds(20)
        ).RunAsync(cancellation.Token);

        // PROCESSIG ***************************************************************************************************
        var drainTimeout = TimeSpan.FromSeconds(15);
        using var processingCancellation = new CancellationTokenSource();
        // One slot per worker: slots are taken before pulling and released by the workers once the message has been
        // processed, i.e. messages are only pulled when they can be processed immediately. This also limits the number of
        // messages in the (otherwise unbounded) channel.
        using var slots = new SemaphoreSlim(SubscriberClient.ConcurrentWorkerCount);
        var channel = Channel.CreateUnbounded<ReceivedMessage>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        using var registration = cancellation.Token.Register(
            callback: () => {
                logger.LogShutdownRequested(drainTimeout);
                channel.Writer.TryComplete();
                processingCancellation.CancelAfter(drainTimeout);
            }
        );

        // WORKER TASKS
        var workerTask = Task.WhenAll(Enumerable.Range(0, SubscriberClient.ConcurrentWorkerCount).Select(_ =>
        {
            var worker = new SubscriberClient(
                logger: logger,
                pubSubClient: pubSubClient,
                projectId: projectId,
                subscriptionId: subscriptionId,
                producer: channel.Reader,
                slots: slots,
                drainTimeout: drainTimeout,
                processor: processor
            );
            return RunWorkerAsync(worker, cancellation.Token, processingCancellation.Token);
        }));

        logger.LogSubscriberClientMessageProcessStarted();

        // MAIN LOOP
        while (!cancellation.IsCancellationRequested)
        {
            // slots taken by this iteration that do not belong to any message (yet)
            var freeSlots = 0;
            try
            {
                // wait until at least one worker is free, then take any other free ones without waiting
                await slots.WaitAsync(cancellation.Token).ConfigureAwait(false);
                freeSlots = 1;
                while (freeSlots < MaxPullCount && slots.Wait(0)) { ++freeSlots; }

                var messages = await pubSubClient
                    .PullAsync(projectId, subscriptionId, freeSlots, cancellation.Token)
                    .ConfigureAwait(false);
                if (messages.ReceivedMessages is { Count: > 0 } receivedMessages)
                {
                    logger.LogSubscriberClientReceivedMessages(receivedMessages.Count);
                    foreach (var message in receivedMessages)
                    {
                        if (!channel.Writer.TryWrite(message))
                        {
                            // shutdown requested: the remaining messages will be redelivered
                            break;
                        }
                        // from now on the slot is released by the worker
                        --freeSlots;
                    }
                }
            }
            catch (OperationCanceledException) { /* noop */ }
            catch (Exception exn)
            {
                logger.LogSubscriberClientPullFailed(exn);
                // NOTE: must not throw on shutdown, otherwise workers would not be awaited
                await Task.Delay(PullRetryDelay, cancellation.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                if (freeSlots > 0)
                {
                    slots.Release(freeSlots);
                }
            }
        }

        // await worker completion
        await workerTask.ConfigureAwait(false);
        // await metric dispatcher completion
        await metricsTask.ConfigureAwait(false);
        // log completion
        logger.LogSubscriberClientMessageProcessStoppedSuccessfully();
    }
}