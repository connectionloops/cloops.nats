using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

/// <summary>Messages can hold personal data, so nothing of their content may reach the log.</summary>
public class UnreadableMessageLogTests : ConsumerTestBase
{
    private const string Secret = "Jane-Doe";

    /// <summary>System.Text.Json names dictionary keys in its path, and repeats what a converter says.</summary>
    [JetStreamTheory]
    [InlineData("""{"scores":{"Jane-Doe":"x"}}""")]
    [InlineData("""{"code":"Jane-Doe"}""")]
    [InlineData("Jane-Doe")]
    public async Task ContentIsNotLogged(string json)
    {
        var original = Assert.ThrowsAny<Exception>(() => BaseNatsUtil.Deserialize(Encoding.UTF8.GetBytes(json), typeof(Report)));
        Assert.Contains("J", original.ToString());
        var data = Encoding.UTF8.GetBytes(json);
        var headers = new NatsHeaders { ["Patient"] = Secret };
        await CreateConsumerAsync(ackWait: TimeSpan.FromSeconds(1));
        (await Client.JsContext.PublishAsync(Subject, data, NatsRawSerializer<byte[]>.Default, headers: headers)).EnsureSuccess();

        Start((_, _) => throw new InvalidOperationException(), s => new(s, typeof(ReportHandler), ReportHandler.Method, ConsumerId), s => s.AddSingleton<ReportHandler>());
        await UntilAsync(() => Task.FromResult(Logs.Text.Contains("delivery 2")));

        Assert.DoesNotContain(Secret, Logs.Text);
        Assert.Contains($"{Subject} of {data.Length} bytes with payload type Report (consumer id {ConsumerId}, message 1 of stream {Stream}, delivery 1)", Logs.Text);
        Assert.Contains(original.GetType().FullName!, Logs.Text);
    }

    [JetStreamFact]
    public async Task ContentOfACoreMessage_IsNotLogged()
    {
        Start((_, _) => throw new InvalidOperationException(), s => new(s, typeof(ReportHandler), ReportHandler.Method), s => s.AddSingleton<ReportHandler>());

        await UntilAsync(async () =>
        {
            await Client.Connection.PublishAsync(Subject, Encoding.UTF8.GetBytes("""{"scores":{"Jane-Doe":"x"}}"""), serializer: NatsRawSerializer<byte[]>.Default);
            return Logs.Text.Contains("Can't process message");
        });

        Assert.DoesNotContain(Secret, Logs.Text);
        Assert.Contains("of 27 bytes with payload type Report", Logs.Text);
    }

    public record Report(Dictionary<string, int>? Scores, [property: JsonConverter(typeof(CodeConverter))] int Code);

    public sealed class ReportHandler
    {
        internal static readonly System.Reflection.MethodInfo Method = typeof(ReportHandler).GetMethod(nameof(Handle))!;

        public Task<NatsAck> Handle(NatsMsg<Report> msg, CancellationToken ct = default) => Task.FromResult(new NatsAck(true));
    }

    private sealed class CodeConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new FormatException($"'{reader.GetString()}' is no code");

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }
}
