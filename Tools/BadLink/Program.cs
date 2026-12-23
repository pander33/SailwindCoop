using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SailwindCoop.Tools
{
    internal static class Program
    {
        // The control port is the listening port + 1; both exist on 127.0.0.1 only.
        private static int Main(string[] args)
        {
            if (args.Length >= 3 && args[0] == "send" && TryPort(args[1], out int target))
                return Send(target + 1, string.Join(" ", args, 2, args.Length - 2));
            if (args.Length != 2 || !TryPort(args[0], out int listen) || !TryPort(args[1], out int server) || listen == server)
            {
                Console.Error.WriteLine("BadLink <listen port> <server port>        run until Ctrl+C\n" +
                    "BadLink send <listen port> <command>       " + BadLinkProxy.Help);
                return 2;
            }

            bool stop = false;
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop = true; };
            using var proxy = new BadLinkProxy(listen, server);
            using var control = BadLinkProxy.NewSocket();
            control.Bind(new IPEndPoint(IPAddress.Loopback, listen + 1));
            Console.WriteLine("Join 127.0.0.1:" + listen + " instead of port " + server + ". Commands: " + BadLinkProxy.Help);
            var buffer = new byte[256];
            while (!stop)
            {
                proxy.Step();
                if (control.Available == 0) continue;
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Loopback, 0);
                    string line = Encoding.ASCII.GetString(buffer, 0, control.ReceiveFrom(buffer, ref from));
                    string reply = proxy.Command(line);
                    Console.WriteLine(DateTime.UtcNow.ToString("HH:mm:ss.fff") + "Z " + line + " -> " + reply);
                    control.SendTo(Encoding.ASCII.GetBytes(reply), from);
                }
                catch (SocketException) { }
            }
            return 0;
        }

        private static int Send(int controlPort, string command)
        {
            using var socket = BadLinkProxy.NewSocket();
            socket.ReceiveTimeout = 2000;
            socket.Connect(new IPEndPoint(IPAddress.Loopback, controlPort));
            socket.Send(Encoding.ASCII.GetBytes(command));
            var buffer = new byte[512];
            try
            {
                string reply = Encoding.ASCII.GetString(buffer, 0, socket.Receive(buffer));
                Console.WriteLine(reply);
                return reply.StartsWith("error", StringComparison.Ordinal) ? 1 : 0;
            }
            catch (SocketException)
            {
                Console.Error.WriteLine("No answer from BadLink.");
                return 1;
            }
        }

        private static bool TryPort(string text, out int port) => int.TryParse(text, out port) && port > 0 && port < 65535;
    }
}
