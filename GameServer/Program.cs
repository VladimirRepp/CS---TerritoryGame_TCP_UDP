using System.Text;

namespace GameServer
{
    /// <summary>
    /// Сервер хранит единственную настоящую копию игрового мира.
    /// Клиенты присылают команды, а не координаты или изменённую карту.
    /// </summary>
    internal static class Program
    {
        private static async Task Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            using var shutdown = new CancellationTokenSource();

            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                shutdown.Cancel();
                Console.WriteLine("\nОстанавливаем сервер...");
            };

            var server = new GameServer(tcpPort: 5000, udpPort: 5001, gameSeconds: 120);
            await server.RunAsync(shutdown.Token);
        }
    }
}