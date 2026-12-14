using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NCoreUtils.Google.Cloud.PubSub;

namespace NCoreUtils.Queue;

internal partial class SubscriberClient(
    ILogger<SubscriberClient> logger,
    IPubSubV1Api pubSubClient,
    string projectId,
    string subscriptionId,
    ChannelReader<ReceivedMessage> producer,
    SemaphoreSlim slots,
    TimeSpan drainTimeout,
    MediaEntryProcessor processor)
{
    public const int ConcurrentWorkerCount = 24;

    public ILogger<SubscriberClient> Logger { get; } = logger;

    public ChannelReader<ReceivedMessage> Producer { get; } = producer;

    public TimeSpan DrainTimeout { get; } = drainTimeout;

    public MediaEntryProcessor Processor { get; } = processor;

    /// <summary>
    ///
    /// </summary>
    /// <returns>
    /// <see langword="true" /> if the message should be acknowleged (i.e. message either has been successfully
    /// processed or is unprocessable)
    /// </returns>
    private async ValueTask<Result> ProcessSingleMessageAsync(
        PubSubMessage message,
        CancellationToken cancellationToken)
    {
        if (message.Data is null)
        {
            return Result.Unprocessable("Message is empty");
        }
        try
        {
            MediaQueueEntry entry;
            try
            {
                entry = JsonSerializer.Deserialize(Convert.FromBase64String(message.Data), MediaProcessingQueueSerializerContext.Default.MediaQueueEntry)
                    ?? throw new InvalidOperationException("Unable to deserialize Pub/Sub request entry");
            }
            catch (Exception exn)
            {
                return Result.Unprocessable(exn);
            }
            var status = await Processor
                .ProcessAsync(entry, message.MessageId ?? string.Empty, cancellationToken)
                .ConfigureAwait(false);
            return status < 400
                ? Result.Success
                // not acknowledged --> redelivered once the acknowledge deadline expires
                : Result.Failure("Implementation specific error occured");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // interrupted by the shutdown: handled by the caller, message must not be acknowledged
            throw;
        }
        catch (Exception exn)
        {
            return Result.Failure(exn);
        }
    }

    public async Task ProcessAsync(
        CancellationToken queueCancellationToken,
        CancellationToken processingCancellationToken)
    {
        while (!queueCancellationToken.IsCancellationRequested)
        {
            try
            {
                var receivedMessage = await Producer.ReadAsync(queueCancellationToken).ConfigureAwait(false);
                try
                {
                    var result = await ProcessSingleMessageAsync(receivedMessage.Message, processingCancellationToken).ConfigureAwait(false);
                    if (VisitResult(result, receivedMessage.Message.MessageId))
                    {
                        if (receivedMessage.AckId is string ackId)
                        {
                            try
                            {
                                await pubSubClient
                                    .AcknowledgeAsync(projectId, subscriptionId, [ackId], CancellationToken.None)
                                    .ConfigureAwait(false);
                                Logger.LogSubscriberClientAcknowlegeSuccess(ackId, receivedMessage.Message.MessageId);
                            }
                            catch (Exception exn)
                            {
                                Logger.LogSubscriberClientAcknowlegeFailed(exn, receivedMessage.Message.MessageId);
                            }
                        }
                        else
                        {
                            Logger.LogSubscriberClientNoAckId(receivedMessage.Message.MessageId);
                        }
                    }
                }
                finally
                {
                    // worker is free again: another message may be pulled
                    slots.Release();
                }
            }
            catch (OperationCanceledException)  when (processingCancellationToken.IsCancellationRequested)
            {
                // drain timeout elapsed: the messages that have not been acknowledged will be redelivered
                Logger.LogShutdownDrainTimedOut(DrainTimeout);
            }
            catch (OperationCanceledException) when (queueCancellationToken.IsCancellationRequested)
            {
                // pull aborted by the shutdown: nothing has been received, nothing to do
            }
            catch (Exception exn)
            {
                // NOTE: OperationCanceledException not caused by the shutdown (e.g. HTTP timeout) is a failure as well
                Logger.LogSubscriberClientWorkerFailed(exn);
                await Task.Delay(TimeSpan.FromMilliseconds(250), queueCancellationToken)
                    .ContinueWith(_ => { /* noop */  }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }
}