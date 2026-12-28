using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AccessReview.Tests.Reminders;

/// <summary>Just enough SMTP to receive mail on a loopback port. It never offers STARTTLS.</summary>
internal sealed class FakeSmtp : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    public FakeSmtp()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _serving = ServeAsync();
    }

    public int Port { get; }

    /// <summary>Accepts connections and then says nothing, like a hung server.</summary>
    public bool Silent { get; init; }

    public string RecipientReply { get; init; } = "250 OK";

    /// <summary>Whole messages as they came over the wire, headers included.</summary>
    public ConcurrentQueue<string> Messages { get; } = new();

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await TalkAsync(client);
            }
        }
        catch (Exception e) when (_stop.IsCancellationRequested && e is OperationCanceledException or SocketException or InvalidOperationException)
        {
            // The test is over.
        }
    }

    private async Task TalkAsync(TcpClient client)
    {
        if (Silent)
        {
            await Task.Delay(Timeout.Infinite, _stop.Token);
        }
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake");
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                var verb = line.Split(' ', ':')[0].ToUpperInvariant();
                if (verb == "DATA")
                {
                    await writer.WriteLineAsync("354 go on");
                    var message = new StringBuilder();
                    while (await reader.ReadLineAsync(_stop.Token) is { } data && data != ".")
                    {
                        message.Append(data).Append("\r\n");
                    }
                    Messages.Enqueue(message.ToString());
                }
                await writer.WriteLineAsync(verb switch
                {
                    "RCPT" => RecipientReply,
                    "QUIT" => "221 bye",
                    _ => "250 OK",
                });
                if (verb == "QUIT")
                {
                    return;
                }
            }
        }
        catch (IOException)
        {
            // The client hung up, which it does after a refusal.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _serving;
        _stop.Dispose();
        _listener.Dispose();
    }
}
