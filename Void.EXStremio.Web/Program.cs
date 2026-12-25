namespace Void.EXStremio.Web {
    public class Program {
        // standalone entry point: blocks until the server stops; the WPF shell calls
        // WebServer.RunAsync directly so it can cancel the server on exit
        public static void Main(string[] args) {
            WebServer.RunAsync(args, CancellationToken.None).GetAwaiter().GetResult();
        }
    }
}