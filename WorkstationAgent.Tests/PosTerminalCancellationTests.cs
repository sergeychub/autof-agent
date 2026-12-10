using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WorkstationAgent.Configuration;
using WorkstationAgent.Infrastructure;
using WorkstationAgent.Services;

namespace WorkstationAgent.Tests;

[TestClass]
public sealed class PosTerminalCancellationTests
{
    [TestMethod]
    [DataRow("1001", "cancelled")]
    [DataRow("0000", "approved")]
    public async Task EarlyCancellationWaitsForPurchaseAndReturnsTheBankResult(string code, string expectedStatus)
    {
        var path = Path.Combine(Path.GetTempPath(), "autof-pos-" + Guid.NewGuid().ToString("N"), "agent.log");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var terminal = new TcpListener(IPAddress.Loopback, 0);
        terminal.Start();
        var settings = new AgentSettings();
        settings.PosTerminal = new PosTerminalSettings
        {
            Enabled = true, Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)terminal.LocalEndpoint).Port, TimeoutSeconds = 8
        };
        var service = new PosTerminalService(settings, new FileLogger(path));
        try
        {
            var purchase = service.PurchaseAsync(new() { RequestId = "payment", Amount = "10" }, deadline.Token);
            using var connection = await terminal.AcceptTcpClientAsync(deadline.Token);
            await using var stream = connection.GetStream();
            Assert.AreEqual("PingDevice", (await ReadDatagramAsync(stream, deadline.Token)).GetProperty("method").GetString());
            Assert.IsFalse(await service.CancelAsync("different-payment", deadline.Token));
            var interrupt = service.CancelAsync("payment", deadline.Token);
            Assert.IsFalse(interrupt.IsCompleted);
            await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"method\":\"PingDevice\"}\0"), deadline.Token);

            Assert.AreEqual("Purchase", (await ReadDatagramAsync(stream, deadline.Token)).GetProperty("method").GetString());
            var message = await ReadDatagramAsync(stream, deadline.Token);
            Assert.AreEqual("ServiceMessage", message.GetProperty("method").GetString());
            Assert.AreEqual("interrupt", message.GetProperty("params").GetProperty("msgType").GetString());
            Assert.IsTrue(await interrupt);
            Assert.IsFalse(purchase.IsCompleted);

            var ack = "{\"method\":\"ServiceMessage\",\"params\":{\"responseCode\":\"0000\"}}\0";
            var result = "{\"method\":\"Purchase\",\"params\":{\"responseCode\":\"" + code + "\"}}\0";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(ack + result), deadline.Token);

            var payment = await purchase;
            Assert.AreEqual(expectedStatus, payment.Status);
            Assert.AreEqual(code, payment.ResponseCode);
            Assert.IsNotNull(payment.RawResponse);
            Assert.IsFalse(await service.CancelAsync("payment", deadline.Token));
            Assert.IsFalse(terminal.Pending());
        }
        finally
        {
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<JsonElement> ReadDatagramAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1];
        while (await stream.ReadAsync(buffer, cancellationToken) > 0)
        {
            if (buffer[0] != 0) bytes.Add(buffer[0]);
            else if (bytes.Count > 0) return JsonSerializer.Deserialize<JsonElement>(bytes.ToArray());
        }

        throw new EndOfStreamException();
    }
}
