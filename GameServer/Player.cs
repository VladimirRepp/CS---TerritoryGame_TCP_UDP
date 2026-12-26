using System.Net;
using System.Net.Sockets;

namespace GameServer
{
    /// <summary>
    /// Один зарегистрированный участник.
    /// TCP используется для регистрации и надёжных служебных сообщений.
    /// UDP endpoint запоминается после первого пакета HELLO от клиента.
    /// </summary>
    internal sealed class Player
    {
        public required int Id { get; init; }
        public required string Name { get; init; }
        public required char Symbol { get; init; }
        public required string Token { get; init; }
        public required TcpClient TcpClient { get; init; }
        public required StreamWriter Writer { get; init; }

        // SemaphoreSlim не запускает отдельный поток: он только не даёт двум
        // асинхронным отправкам одновременно перемешать строки TCP.
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        public int X { get; set; }
        public int Y { get; set; }
        public int Score { get; set; } = 1;
        public bool Active { get; set; } = true;
        public IPEndPoint? UdpEndpoint { get; set; }
    }

}
