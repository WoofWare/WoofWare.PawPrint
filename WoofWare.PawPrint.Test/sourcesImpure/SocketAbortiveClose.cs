using System;
using System.Net;
using System.Net.Sockets;

// An abortive close of a loopback connection to the guest's own listener, as
// both flavours' real runtimes agree on it: a client lingering for no time
// resets the connection when it closes, rather than shutting it down in
// order.
//
// First pair: the client sends 100 bytes, sets `LingerState` to {1, 0} and
// closes. The server reads the 100 bytes, then its receive throws with
// SocketError.ConnectionReset, and a later one answers 0; its send throws. A
// fresh socket binds the client's endpoint at once, since the reset freed it;
// `BindAttempts` says why that is tried more than once.
// Second pair: `Close(0)`, which closes abortively whatever the linger, does
// the same to a server that has read nothing.
//
// The exit code is the index of the first check that failed; 0 means all
// passed. 7 means that the client's endpoint was in use on every attempt.
class Program
{
    // How many connections the first pair's scenario may use to find one whose
    // port binds again. On a real host the bind can fail although the reset freed
    // the port: Linux lets a connecting socket share an ephemeral port with an
    // unrelated connection (one in TIME_WAIT included), and that connection then
    // refuses the bind. A kernel which did not free the port fails every attempt.
    const int BindAttempts = 5;

    static Socket Listener()
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);
        return listener;
    }

    static (Socket client, Socket server) Pair(Socket listener)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        var server = listener.Accept();
        server.Blocking = false;
        return (client, server);
    }

    // Waits for something to read, as a real Darwin kernel's loopback
    // delivers on a thread of its own. Data and the reset after it are
    // delivered separately, so each needs a wait.
    static bool Readable(Socket socket) => socket.Poll(5_000_000, SelectMode.SelectRead);

    static bool ReceiveThrowsReset(Socket socket, byte[] buffer)
    {
        try
        {
            socket.Receive(buffer);
            return false;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            return true;
        }
    }

    static bool SendThrows(Socket socket)
    {
        try
        {
            socket.Send(new byte[] { 1, 2, 3 });
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    // The first pair: 0, or the index of the check that failed. 7 means that the
    // client's port was in use, and nothing else; any other failure to bind it
    // escapes as the exception it is.
    //
    // The listener is this attempt's own because Linux walks the ephemeral ports
    // from a cursor kept per destination: after a clash, another connection to
    // the same listener would get a nearby port, which is likelier than most to
    // clash as well.
    static int LingerForNoTime(byte[] buffer)
    {
        using var listener = Listener();
        var (client, server) = Pair(listener);
        using var _ = server;
        var clientEndPoint = (IPEndPoint)client.LocalEndPoint!;
        if (client.Send(new byte[100]) != 100) return 1;
        client.LingerState = new LingerOption(true, 0);
        client.Close();

        if (!Readable(server)) return 2;
        if (server.Receive(buffer) != 100) return 3;
        if (!Readable(server) || !ReceiveThrowsReset(server, buffer)) return 4;
        if (server.Receive(buffer) != 0) return 5;
        if (!SendThrows(server)) return 6;

        using var fresh = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            fresh.Bind(clientEndPoint);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return 7;
        }

        return 0;
    }

    // The second pair: 0, or the index of the check that failed.
    static int CloseWithTimeoutZero(byte[] buffer)
    {
        using var listener = Listener();
        var (client, server) = Pair(listener);
        using var _ = server;
        client.Close(0);

        if (!Readable(server)) return 8;
        if (!ReceiveThrowsReset(server, buffer)) return 9;
        if (server.Receive(buffer) != 0) return 10;

        return 0;
    }

    static int Main()
    {
        var buffer = new byte[4096];

        int first = 7;
        for (int attempt = 0; attempt < BindAttempts && first == 7; attempt++)
        {
            first = LingerForNoTime(buffer);
        }

        return first != 0 ? first : CloseWithTimeoutZero(buffer);
    }
}
