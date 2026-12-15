using System;
using System.IO.Pipes;
using System.Threading.Tasks;
using NUnit.Framework;
using Xilium.CefGlue.Common.Shared.RendererProcessCommunication;

namespace CefGlue.Tests;

public class CrashPipeTests
{
    [Test]
    public async Task DisposeDuringPartialReport_StopsListenerWithoutWaitingForClient()
    {
        var name = Guid.NewGuid().ToString();
        using var server = new PipeServer(name);
        var received = false;
        server.MessageReceived += _ => received = true;
        using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        await client.WriteAsync(BitConverter.GetBytes(100));
        await client.WriteAsync(new byte[2]);
        server.Dispose();
        server.Dispose();
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(received);
    }

    [Test]
    public async Task CompleteReport_RoundTripsUnicode()
    {
        var name = Guid.NewGuid().ToString();
        using var server = new PipeServer(name);
        var message = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MessageReceived += text => message.TrySetResult(text);
        using var client = new PipeClient(name);
        client.SendMessage("렌더러 종료");
        Assert.AreEqual("렌더러 종료", await message.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
