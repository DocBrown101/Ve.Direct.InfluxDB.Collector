using System.Threading.Channels;
using InfluxDB.Client;
using InfluxDB.Client.Api.Domain;
using InfluxDB.Client.Core.Exceptions;
using InfluxDB.Client.Writes;

namespace Ve.Direct.InfluxDB.Collector.Metrics;

internal sealed class MetricsClient : IFrameOutput
{
    private const int MaxFramesPerBatch = 100;
    private const int MaxQueuedFrames = 3_600;
    private readonly string metricPrefix;
    private readonly string hostName;
    private readonly Func<List<PointData>, CancellationToken, Task> writePointsToDataBase;
    private readonly InfluxDBClient? influxDBClient;
    private readonly Func<CancellationToken, Task> waitForNextWrite;
    private readonly bool calculateMissingMetrics;
    private readonly CancellationTokenSource stopWaiting = new();
    private readonly CancellationTokenSource writerCancellation = new();
    private readonly ChannelWriter<List<PointData>> payloadWriter;
    private readonly Task writerTask;
    private int disposeState;

    internal MetricsClient(CollectorConfiguration configuration)
        : this(
            configuration.InfluxMetricPrefix,
            Environment.MachineName,
            CreateDatabaseWriter(configuration),
            TimeSpan.FromSeconds(configuration.InfluxWriteInterval),
            configuration.CalculateMissingMetrics)
    {
    }

    internal MetricsClient(
        string metricPrefix,
        string hostName,
        Func<List<PointData>, CancellationToken, Task> writePoints,
        TimeSpan? writeInterval = null,
        bool calculateMissingMetrics = true,
        Func<CancellationToken, Task>? waitForNextWrite = null)
        : this(
            metricPrefix,
            hostName,
            new DatabaseWriter(null, writePoints),
            writeInterval ?? TimeSpan.FromSeconds(10),
            calculateMissingMetrics,
            waitForNextWrite)
    {
    }

    private MetricsClient(
        string metricPrefix,
        string hostName,
        DatabaseWriter databaseWriter,
        TimeSpan writeInterval,
        bool calculateMissingMetrics,
        Func<CancellationToken, Task>? waitForNextWrite = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(writeInterval, TimeSpan.Zero);

        this.metricPrefix = metricPrefix;
        this.hostName = hostName;
        this.writePointsToDataBase = databaseWriter.WritePoints;
        this.influxDBClient = databaseWriter.Client;
        this.waitForNextWrite = waitForNextWrite ?? (token => Task.Delay(writeInterval, token));
        this.calculateMissingMetrics = calculateMissingMetrics;
        var payloadChannel = Channel.CreateBounded<List<PointData>>(
            new BoundedChannelOptions(MaxQueuedFrames) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            _ => ConsoleLogger.Warning("InfluxDB queue full; dropped the oldest queued frame."));
        this.payloadWriter = payloadChannel.Writer;
        this.writerTask = this.ConsumePayloadsAsync(payloadChannel.Reader);
    }

    public void WriteFrameData(string portName, IReadOnlyDictionary<string, string> frame, CancellationToken ct)
    {
        try
        {
            var metrics = MetricsCompositor.ComposeMetrics(frame, this.calculateMissingMetrics);
            ConsoleLogger.Debug($"Received metrics for device {metrics.SerialNumber} on {portName}.");
            ct.ThrowIfCancellationRequested();
            var payload = this.CreatePayload(metrics, DateTime.UtcNow);
            if (payload.Count > 0 && !this.payloadWriter.TryWrite(payload))
            {
                throw new ObjectDisposedException(nameof(MetricsClient));
            }
        }
        catch (ArgumentException exception)
        {
            ConsoleLogger.Warning($"Metrics from {portName} were ignored: {exception.Message}");
        }
        catch (FormatException exception)
        {
            ConsoleLogger.Warning($"Metrics from {portName} contain an invalid number: {exception.Message}");
        }
        catch (OverflowException exception)
        {
            ConsoleLogger.Warning($"Metrics from {portName} contain a number outside the supported range: {exception.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposeState, 1) != 0)
        {
            return;
        }

        this.payloadWriter.TryComplete();
        this.writerCancellation.CancelAfter(TimeSpan.FromSeconds(5));
        this.stopWaiting.Cancel();
        try
        {
            this.writerTask.GetAwaiter().GetResult();
        }
        finally
        {
            this.stopWaiting.Dispose();
            this.writerCancellation.Dispose();
            this.influxDBClient?.Dispose();
        }
    }

    internal List<PointData> CreatePayload(MetricsTransmissionModel metrics, DateTime timestamp)
    {
        var points = new List<PointData>(5);
        this.AddMeasurement(points, "battery", metrics, timestamp,
            ("voltage", metrics.BatteryVoltageMillivolts),
            ("current", metrics.BatteryCurrentMilliamps),
            ("power", metrics.CalculatedBatteryPowerMilliwatts));
        this.AddMeasurement(points, "panel", metrics, timestamp,
            ("voltage", metrics.PanelVoltageMillivolts),
            ("current", metrics.CalculatedPanelCurrentMilliamps),
            ("power", metrics.PanelPowerWatts));
        this.AddMeasurement(points, "load", metrics, timestamp,
            ("current", metrics.LoadCurrentMilliamps),
            ("power", metrics.CalculatedLoadPowerMilliwatts),
            ("Status", metrics.LoadState));
        this.AddMeasurement(points, "today", metrics, timestamp,
            ("yield", metrics.TodayYieldWattHours),
            ("power", metrics.TodayMaximumPowerWatts));
        this.AddMeasurement(points, "VICTRON", metrics, timestamp,
            ("CS_Status", metrics.ChargerState),
            ("ERR_Status", metrics.ErrorCode),
            ("MPPT_Status", metrics.TrackerState));
        return points;
    }

    private static DatabaseWriter CreateDatabaseWriter(CollectorConfiguration configuration)
    {
        var client = new InfluxDBClient(
            new InfluxDBClientOptions.Builder()
                .Url(configuration.InfluxDbUrl)
                .Bucket(configuration.InfluxDbBucket)
                .Org(configuration.InfluxDbOrg)
                .Build());
        var writeApi = client.GetWriteApiAsync();
        return new DatabaseWriter(
            client,
            (points, cancellationToken) => writeApi.WritePointsAsync(points, cancellationToken: cancellationToken));
    }

    private void AddMeasurement(
        List<PointData> points,
        string measurement,
        MetricsTransmissionModel metrics,
        DateTime timestamp,
        params (string Name, long? Value)[] fields)
    {
        var point = PointData.Measurement($"{this.metricPrefix}_{measurement}")
            .Tag("host", this.hostName)
            .Tag("device", metrics.SerialNumber);
        foreach (var (name, value) in fields)
        {
            if (value is not null)
            {
                point = point.Field(name, value.Value);
            }
        }

        if (point.HasFields())
        {
            points.Add(point.Timestamp(timestamp, WritePrecision.Ms));
        }
    }

    private async Task ConsumePayloadsAsync(ChannelReader<List<PointData>> payloadReader)
    {
        var ct = this.writerCancellation.Token;
        List<PointData> batch = [];
        try
        {
            while (true)
            {
                try
                {
                    await this.waitForNextWrite(this.stopWaiting.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (this.stopWaiting.IsCancellationRequested)
                {
                    // Shutdown skips the interval, but allows the final writes to finish.
                }

                var flushing = this.stopWaiting.IsCancellationRequested;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (batch.Count == 0)
                    {
                        for (var frames = 0; frames < MaxFramesPerBatch && payloadReader.TryRead(out var payload); frames++)
                        {
                            batch.AddRange(payload);
                        }
                    }

                    if (batch.Count == 0)
                    {
                        break;
                    }

                    try
                    {
                        await this.writePointsToDataBase(batch, ct).WaitAsync(ct).ConfigureAwait(false);
                        ConsoleLogger.Debug($"InfluxDB write completed: {batch.Count} points sent.");
                    }
                    catch (HttpException exception) when (exception is BadRequestException or UnauthorizedException
                        or ForbiddenException or NotFoundException or RequestEntityTooLargeException or UnprocessableEntityException)
                    {
                        ConsoleLogger.Error($"InfluxDB rejected {batch.Count} points ({exception.GetType().Name}); skipping retry: {exception.Message}");
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        ConsoleLogger.Error(exception);
                        if (flushing)
                        {
                            ConsoleLogger.Warning("Final InfluxDB write failed; unsent frames will be lost.");
                        }
                        break;
                    }

                    batch.Clear();
                }

                if (flushing)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ConsoleLogger.Warning("InfluxDB shutdown timed out; unsent frames may be lost.");
        }
    }

    private sealed record DatabaseWriter(
        InfluxDBClient? Client,
        Func<List<PointData>, CancellationToken, Task> WritePoints);
}
