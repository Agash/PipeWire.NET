#pragma warning disable CA1303 // The texts of a sample are English only.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.SampleConsole;

// A tone through a filter that halves it, into the default sink. The links end with the nodes, so nothing here outlives
// the process.
[SupportedOSPlatform("linux")]
internal static class FilterCommand
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        int seconds = Program.Seconds(args, 8);
        await using Session session = await Session
            .ConnectAsync("sample-filter", cancellationToken)
            .ConfigureAwait(false);

        // Generated, so it works on a computer without a microphone.
        await using PipeWireAudioOutput tone = CreateTone(session.Context);
        tone.Connect(PipeWireTarget.Any, new() { AutoConnect = false }, cancellationToken);
        uint toneNode = await tone.WaitForNodeIdAsync(cancellationToken).ConfigureAwait(false);

        await using var filter = new PipeWireFilter(session.Context, "sample_gain");
        PipeWireAudioPort input = filter.AddAudioPort(SpaDirection.Input, "in");
        PipeWireAudioPort output = filter.AddAudioPort(SpaDirection.Output, "out");

        long cycles = 0;
        filter.ProcessCallback = (_, cycle) =>
        {
            // On the realtime thread: nothing here allocates or waits.
            Span<float> dry = input.GetSamples(cycle);
            Span<float> wet = output.GetSamples(cycle);
            for (int i = 0; i < Math.Min(dry.Length, wet.Length); i++)
            {
                wet[i] = dry[i] * 0.5f;
            }

            Interlocked.Increment(ref cycles);
        };
        uint filterNode = await filter
            .ConnectAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await LinkAsync(session.Registry, toneNode, filterNode, cancellationToken)
            .ConfigureAwait(false);
        PipeWireNode? sink = await GraphCommands
            .DefaultSinkNodeAsync(session, cancellationToken)
            .ConfigureAwait(false);
        if (sink is null)
        {
            Console.WriteLine("This session has no default sink; the filter runs unheard.");
        }
        else
        {
            await LinkAsync(session.Registry, filterNode, sink.Id, cancellationToken)
                .ConfigureAwait(false);
        }

        using var second = new PeriodicTimer(TimeSpan.FromSeconds(1), TimeProvider.System);
        long before = 0;
        for (int left = seconds; left > 0; left--)
        {
            await second.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            long now = Interlocked.Read(ref cycles);
            Console.WriteLine(
                string.Create(CultureInfo.InvariantCulture, $"  {now - before} cycles/s")
            );
            before = now;
        }

        return 0;
    }

    private static PipeWireAudioOutput CreateTone(PipeWireContext context)
    {
        double phase = 0;
        return new PipeWireAudioOutput(context, "sample_tone", sampleRate: 48000, channels: 1)
        {
            FillSamples = buffer =>
            {
                Span<float> samples;
                unsafe
                {
                    // The default format is 32-bit float.
                    samples = MemoryMarshal.Cast<byte, float>(buffer.Samples);
                }

                foreach (ref float sample in samples)
                {
                    phase += Math.Tau * 440.0 / buffer.SampleRate;
                    sample = (float)(Math.Sin(phase) * 0.15);
                }

                return samples.Length * sizeof(float);
            },
        };
    }

    private static async Task LinkAsync(
        PipeWireRegistry registry,
        uint from,
        uint to,
        CancellationToken cancellationToken
    )
    {
        PipeWirePort output = await PortAsync(from, SpaDirection.Output).ConfigureAwait(false);
        PipeWirePort input = await PortAsync(to, SpaDirection.Input).ConfigureAwait(false);
        PipeWireLink link = await registry
            .CreateLinkAsync(output, input, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        Console.WriteLine($"Linked node [{from}] to [{to}] with link [{link.Id}].");

        Task<PipeWirePort> PortAsync(uint node, SpaDirection direction) =>
            registry.WaitForAsync(
                graph =>
                    graph.GetPortsForNode(node).FirstOrDefault(port => port.Direction == direction),
                cancellationToken
            );
    }
}
