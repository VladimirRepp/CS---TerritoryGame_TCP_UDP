using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GameServer
{
    /// <summary>
    /// Простая игровая логика и сетевой сервер в одном месте — так учебный пример
    /// легче проследить от получения пакета до изменения клетки.
    /// </summary>
    internal sealed class GameServer
    {
        private const int Width = 20;
        private const int Height = 10;
        private const int MaxPlayers = 4;

        private readonly int _tcpPort;
        private readonly int _udpPort;
        private readonly int _gameSeconds;
        private readonly TcpListener _listener;
        private readonly UdpClient _udp;
        private readonly object _stateLock = new();

        private readonly List<Player> _players = new();
        // Здесь хранится символ владельца клетки; '\0' означает свободную клетку.
        private readonly char[,] _territory = new char[Width, Height];

        private bool _gameStarted;
        private bool _gameFinished;
        private DateTime _gameEndsAtUtc;
        private long _stateVersion;
        private int _winnerId;

        public GameServer(int tcpPort, int udpPort, int gameSeconds)
        {
            _tcpPort = tcpPort;
            _udpPort = udpPort;
            _gameSeconds = gameSeconds;
            _listener = new TcpListener(IPAddress.Any, _tcpPort);
            _udp = new UdpClient(_udpPort);
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            _listener.Start();

            Console.WriteLine("=== TERRITORY GAME SERVER ===");
            Console.WriteLine($"TCP-сервер запущен на порту {_tcpPort}.");
            Console.WriteLine($"UDP-сервер запущен на порту {_udpPort}.");
            Console.WriteLine("Ожидание игроков... (Ctrl+C — остановка)\n");

            // AcceptLoopAsync принимает новые TCP-подключения.
            // UdpLoopAsync независимо ждёт UDP-пакеты. Оба метода используют await,
            // поэтому сервер не блокируется в ожидании одного клиента или пакета.
            var tcpTask = AcceptLoopAsync(cancellationToken);
            var udpTask = UdpLoopAsync(cancellationToken);

            try
            {
                await Task.WhenAll(tcpTask, udpTask);
            }
            catch (OperationCanceledException)
            {
                // Нормальное завершение по Ctrl+C.
            }
            catch (ObjectDisposedException)
            {
                // Сокеты закрылись при остановке сервера.
            }
            finally
            {
                _listener.Stop();
                _udp.Dispose();

                lock (_stateLock)
                {
                    foreach (var player in _players)
                        player.TcpClient.Dispose();
                }

                Console.WriteLine("Сервер остановлен.");
            }
        }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken);

                // Каждый TCP-клиент обслуживается отдельной асинхронной задачей.
                // Это не ручной Thread: выполнение приостанавливается на await,
                // пока сеть не принесёт данные.
                _ = HandleTcpClientAsync(client, cancellationToken);
            }
        }

        private async Task HandleTcpClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            Player? player = null;
            var stream = client.GetStream();

            // TCP — поток байтов. StreamReader/Writer вместе с разделителем строки
            // превращают поток в сообщения: одна строка = одна команда/ответ.
            // Без такого правила границы сообщений в TCP не определены.
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            try
            {
                string? registration = await reader.ReadLineAsync(cancellationToken);
                if (registration is null)
                    return;

                string[] fields = registration.Split(';');
                if (fields.Length != 2 || fields[0] != "REGISTER" || !IsValidName(fields[1]))
                {
                    await writer.WriteLineAsync("ERROR;Некорректная регистрация");
                    return;
                }

                bool startGameNow = false;
                string rejection = "";

                lock (_stateLock)
                {
                    if (_gameStarted || _players.Count >= MaxPlayers)
                    {
                        rejection = "Игра уже началась или достигнут лимит в 4 игрока";
                    }
                    else
                    {
                        int id = _players.Count + 1;
                        (int x, int y) = StartPosition(id);
                        player = new Player
                        {
                            Id = id,
                            Name = fields[1],
                            Symbol = (char)('A' + id - 1),
                            Token = Guid.NewGuid().ToString("N"),
                            TcpClient = client,
                            Writer = writer,
                            X = x,
                            Y = y
                        };

                        _players.Add(player);
                        _territory[x, y] = player.Symbol;

                        Console.WriteLine($"Игрок {player.Name} подключился (ID {player.Id}, символ {player.Symbol}).");

                        if (!_gameStarted && _players.Count(p => p.Active) >= 2)
                        {
                            _gameStarted = true;
                            _gameEndsAtUtc = DateTime.UtcNow.AddSeconds(_gameSeconds);
                            _stateVersion++;
                            startGameNow = true;
                        }
                    }
                }

                if (player is null)
                {
                    await writer.WriteLineAsync($"ERROR;{rejection}");
                    return;
                }

                // Сообщение WELCOME передаёт идентификатор и секретный для этой
                // игровой сессии токен. Токен связывает UDP-команды с регистрацией.
                await SendTcpAsync(player,
                    $"WELCOME;{player.Id};{player.Symbol};{player.X};{player.Y};{_udpPort};{_gameSeconds};{player.Token}");

                if (startGameNow)
                    await BeginGameAsync();

                // TCP-соединение оставляем открытым. EOF или ошибка чтения сообщит,
                // что клиент закрыл приложение или потерял соединение.
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(cancellationToken);
                    if (line is null)
                        break;

                    if (line == "BYE")
                        break;
                    // После регистрации клиенту не нужно слать игровую логику по TCP.
                    // Неизвестные служебные строки безопасно игнорируются.
                }
            }
            catch (OperationCanceledException)
            {
                // Сервер останавливается.
            }
            catch (IOException)
            {
                // Обычно означает, что клиент отключился.
            }
            catch (SocketException)
            {
                // Сетевая ошибка конкретного клиента.
            }
            finally
            {
                if (player is not null)
                    await MarkDisconnectedAsync(player);

                client.Dispose();
            }
        }

        private async Task BeginGameAsync()
        {
            List<Player> players;
            lock (_stateLock)
                players = _players.Where(p => p.Active).ToList();

            Console.WriteLine("\nИгра началась!");
            foreach (Player player in players)
            {
                await SendTcpAsync(player, $"START;{_gameSeconds}");
                Console.WriteLine($"{player.Name}: стартовая позиция ({player.X}, {player.Y}).");
            }

            // Начальный UDP-снимок уйдёт тем игрокам, которые уже прислали HELLO.
            await BroadcastStateAsync();
            _ = RunGameTimerAsync();
        }

        private async Task RunGameTimerAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));

                    bool shouldFinish;
                    lock (_stateLock)
                        shouldFinish = _gameStarted && !_gameFinished && DateTime.UtcNow >= _gameEndsAtUtc;

                    if (shouldFinish)
                    {
                        await FinishGameAsync();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Ошибка игрового таймера: {ex.Message}");
            }
        }

        private async Task UdpLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                UdpReceiveResult packet = await _udp.ReceiveAsync(cancellationToken);
                string message = Encoding.UTF8.GetString(packet.Buffer);

                // UDP — доставка отдельных датаграмм без предварительного соединения.
                // Пакет может потеряться, прийти не по порядку или продублироваться.
                // Поэтому сервер проверяет каждое сообщение, а состояние мира хранит
                // сам. Клиент не имеет права прислать готовые координаты/владельцев клеток.
                string[] fields = message.Split(';');

                if (fields.Length == 3 && fields[0] == "HELLO" &&
                    int.TryParse(fields[1], out int helloId))
                {
                    await RegisterUdpEndpointAsync(helloId, fields[2], packet.RemoteEndPoint);
                    continue;
                }

                if (fields.Length == 4 && fields[0] == "MOVE" &&
                    int.TryParse(fields[1], out int playerId))
                {
                    bool moved = TryMove(playerId, fields[2], fields[3], packet.RemoteEndPoint);
                    if (moved)
                        await BroadcastStateAsync();
                }
                // Некорректная датаграмма просто игнорируется: она не меняет игру.
            }
        }

        private async Task RegisterUdpEndpointAsync(int playerId, string token, IPEndPoint endpoint)
        {
            Player? player;
            string? snapshot = null;

            lock (_stateLock)
            {
                player = _players.FirstOrDefault(p => p.Id == playerId && p.Active);
                if (player is null || player.Token != token)
                    return;

                // Клиент использует тот же локальный UDP-сокет для отправки команд
                // и получения обновлений, поэтому сервер может отвечать на этот endpoint.
                player.UdpEndpoint = new IPEndPoint(endpoint.Address, endpoint.Port);

                if (_gameStarted)
                    snapshot = BuildStateMessageLocked();
            }

            if (snapshot is not null && player?.UdpEndpoint is not null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(snapshot);
                await _udp.SendAsync(bytes, player.UdpEndpoint);
            }
        }

        private bool TryMove(int playerId, string token, string direction, IPEndPoint endpoint)
        {
            lock (_stateLock)
            {
                if (!_gameStarted || _gameFinished)
                    return false;

                Player? player = _players.FirstOrDefault(p => p.Id == playerId);
                if (player is null || !player.Active || player.Token != token ||
                    player.UdpEndpoint is null || !player.UdpEndpoint.Equals(endpoint))
                    return false;

                int newX = player.X;
                int newY = player.Y;

                switch (direction)
                {
                    case "UP": newY--; break;
                    case "DOWN": newY++; break;
                    case "LEFT": newX--; break;
                    case "RIGHT": newX++; break;
                    default: return false;
                }

                // Сначала проверяем границы и занятость, и только потом изменяем мир.
                // Это гарантирует, что ошибочная команда не оставит частичных изменений.
                if (newX < 0 || newX >= Width || newY < 0 || newY >= Height)
                    return false;

                bool anotherPlayerIsHere = _players.Any(other =>
                    other.Active && other.Id != player.Id && other.X == newX && other.Y == newY);
                if (anotherPlayerIsHere)
                    return false;

                char owner = _territory[newX, newY];
                if (owner != '\0' && owner != player.Symbol)
                    return false;

                player.X = newX;
                player.Y = newY;

                if (owner == '\0')
                {
                    _territory[newX, newY] = player.Symbol;
                    player.Score++;
                    Console.WriteLine($"{player.Name} захватил клетку ({newX}, {newY}).");
                }
                else
                {
                    Console.WriteLine($"{player.Name} переместился на свою территорию ({newX}, {newY}).");
                }

                _stateVersion++;
                return true;
            }
        }

        private async Task MarkDisconnectedAsync(Player player)
        {
            bool changed = false;
            List<Player> recipients;

            lock (_stateLock)
            {
                if (player.Active)
                {
                    player.Active = false;
                    player.UdpEndpoint = null;
                    _stateVersion++;
                    changed = true;
                }

                recipients = _players.Where(p => p.Active && p.Id != player.Id).ToList();
            }

            if (!changed)
                return;

            Console.WriteLine($"Игрок {player.Name} отключился. Его территория остаётся на карте.");

            foreach (Player other in recipients)
                await SendTcpAsync(other, $"NOTICE;Игрок {player.Name} отключился");

            await BroadcastStateAsync();
        }

        private async Task FinishGameAsync()
        {
            List<Player> players;
            int winnerId;
            string winnerName;
            string resultSummary;

            lock (_stateLock)
            {
                if (_gameFinished)
                    return;

                _gameFinished = true;
                _winnerId = 0;

                int bestScore = _players.Count == 0 ? 0 : _players.Max(p => p.Score);
                List<Player> leaders = _players.Where(p => p.Score == bestScore).ToList();

                if (leaders.Count == 1)
                    _winnerId = leaders[0].Id;

                winnerId = _winnerId;
                winnerName = winnerId == 0 ? "НИЧЬЯ" : _players.First(p => p.Id == winnerId).Name;
                players = _players.ToList();
                resultSummary = string.Join("~", players.Select(p => $"{p.Id},{p.Name},{p.Score}"));
                _stateVersion++;
            }

            Console.WriteLine("\nИгра завершена!");
            foreach (Player player in players)
                Console.WriteLine($"{player.Name}: {player.Score} клеток.");

            Console.WriteLine(winnerId == 0 ? "Результат: ничья." : $"Победитель: {winnerName}");

            // Итог отправляется по TCP, потому что это важное сообщение, которое
            // нельзя терять вместе с отдельной UDP-датаграммой.
            foreach (Player player in players.Where(p => p.Active))
                await SendTcpAsync(player, $"RESULT;{winnerId};{winnerName};{resultSummary}");

            await BroadcastStateAsync();
        }

        private async Task BroadcastStateAsync()
        {
            string message;
            List<IPEndPoint> endpoints;

            lock (_stateLock)
            {
                message = BuildStateMessageLocked();
                endpoints = _players
                    .Where(p => p.Active && p.UdpEndpoint is not null)
                    .Select(p => new IPEndPoint(p.UdpEndpoint!.Address, p.UdpEndpoint.Port))
                    .ToList();
            }

            byte[] bytes = Encoding.UTF8.GetBytes(message);
            foreach (IPEndPoint endpoint in endpoints)
            {
                try
                {
                    await _udp.SendAsync(bytes, endpoint);
                }
                catch (SocketException)
                {
                    // Ошибка отправки одному клиенту не должна останавливать сервер.
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private string BuildStateMessageLocked()
        {
            // Карта передаётся как 200 символов в порядке строк: сначала y=0,
            // затем y=1 и так далее. Это простой формат без JSON и бинарной сериализации.
            var owners = new StringBuilder(Width * Height);
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    owners.Append(_territory[x, y] == '\0' ? '.' : _territory[x, y]);

            int secondsLeft = !_gameStarted || _gameFinished
                ? 0
                : Math.Max(0, (int)Math.Ceiling((_gameEndsAtUtc - DateTime.UtcNow).TotalSeconds));

            string phase = _gameFinished ? "FINISHED" : _gameStarted ? "RUNNING" : "WAITING";
            string players = string.Join("~", _players.Select(p =>
                $"{p.Id},{p.Symbol},{p.X},{p.Y},{p.Score},{(p.Active ? 1 : 0)},{p.Name}"));

            return $"STATE;{_stateVersion};{phase};{secondsLeft};{_winnerId};{owners};{players}";
        }

        private static async Task SendTcpAsync(Player player, string message)
        {
            await player.SendLock.WaitAsync();
            try
            {
                await player.Writer.WriteLineAsync(message);
                await player.Writer.FlushAsync();
            }
            catch (IOException)
            {
                // Чтение TCP в обработчике клиента обнаружит закрытие соединения.
            }
            catch (ObjectDisposedException)
            {
                // Клиент уже отключился.
            }
            finally
            {
                player.SendLock.Release();
            }
        }

        private static bool IsValidName(string name)
        {
            if (name.Length is < 1 or > 16)
                return false;

            // Ограничение делает текстовый протокол понятным: имя не может содержать
            // разделители ';' ',' '~', которые используются для разделения полей.
            return name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        }

        private static (int x, int y) StartPosition(int id) => id switch
        {
            1 => (2, 2),
            2 => (17, 7),
            3 => (2, 7),
            _ => (17, 2)
        };
    }

}
