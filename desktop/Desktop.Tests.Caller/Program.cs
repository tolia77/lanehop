using HelperProtocol;

// Connects to the socket in the first argument. Sends one request for every line it reads, and
// answers with the status and the number of descriptors that came along. "Input 30 42" presses the
// left button and those keys.
using var socket = HelperSocket.Connect(args[0]);
var buffer = new byte[Messages.MaxSize];
while (Console.ReadLine() is { } line)
{
    try
    {
        var words = line.Split(' ');
        var kind = Enum.Parse<RequestKind>(words[0]);
        socket.Send(
            kind == RequestKind.Input
                ? Messages.InputRequest([InputEvent.Button(PointerButton.Left, true), .. words[1..].Select(k => InputEvent.Key(ushort.Parse(k), true))])
                : Messages.Request(kind),
            [], TimeSpan.FromSeconds(5));
        var received = socket.Receive(buffer, TimeSpan.FromSeconds(5));
        var (status, _) = received.IsClosed
            ? default
            : Messages.ReadReply(buffer.AsSpan(0, received.Length), received.Descriptors);
        Console.WriteLine(received.IsClosed ? "closed" : $"{status} {received.Descriptors.Length}");
    }
    catch (IOException)
    {
        Console.WriteLine("closed");
    }
}
