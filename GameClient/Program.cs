using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GameClient
{
    /// <summary>
    /// Клиент отвечает за ввод клавиш и отображение.
    /// Он не меняет территорию и не решает, допустим ли ход: это делает сервер.
    /// </summary>
    internal static class Program
    {
        private static readonly object ConsoleLock = new();

        private static async Task Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== TERRITORY GAME ===\n");

            Console.Write("Введите IP сервера: ");
            string host = (Console.ReadLine() ?? "").Trim();

            Console.Write("Введите TCP-порт [5000]: ");
            string portText = (Console.ReadLine() ?? "").Trim();
            int tcpPort = string.IsNullOrEmpty(portText) ? 5000 :
                int.TryParse(portText, out int parsedPort) ? parsedPort : 0;

            Console.Write("Введите имя игрока (буквы, цифры, _ или -, 1–16 символов): ");
            string name = (Console.ReadLine() ?? "").Trim();

            if (tcpPort is < 1 or > 65535 || !IsValidName(name))
            {
                Console.WriteLine("Порт или имя введены некорректно.");
                Console.WriteLine("Введите ENTER для выхода.");
                Console.ReadLine();
                return;
            }

            try
            {
                await RunClientAsync(host, tcpPort, name);
            }
            catch (SocketException ex)
            {
                Console.WriteLine($"Не удалось подключиться к серверу: {ex.Message}");
            }
            catch (IOException ex)
            {
                Console.WriteLine($"Ошибка сетевого обмена: {ex.Message}");
            }
        }

        private static async Task RunClientAsync(string host, int tcpPort, string name)
        {
            using var tcp = new TcpClient();
            Console.WriteLine("\nПодключение к серверу...");
            await tcp.ConnectAsync(host, tcpPort);

            NetworkStream stream = tcp.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            // Клиент сам начинает TCP-соединение с IP-адресом и портом сервера.
            // IP указывает компьютер/сетевой интерфейс, порт — конкретное приложение.
            await writer.WriteLineAsync($"REGISTER;{name}");

            string? welcome = await reader.ReadLineAsync();
            if (welcome is null)
                throw new IOException("Сервер закрыл соединение во время регистрации.");

            string[] welcomeFields = welcome.Split(';');
            if (welcomeFields.Length < 2 || welcomeFields[0] != "WELCOME")
            {
                Console.WriteLine(welcome.StartsWith("ERROR;", StringComparison.Ordinal)
                    ? $"Регистрация отклонена: {welcome[6..]}"
                    : $"Неожиданный ответ сервера: {welcome}");
                return;
            }

            if (welcomeFields.Length != 8 ||
                !int.TryParse(welcomeFields[1], out int playerId) ||
                !char.TryParse(welcomeFields[2], out char symbol) ||
                !int.TryParse(welcomeFields[5], out int udpPort))
                throw new IOException("Сервер прислал некорректные данные регистрации.");

            string token = welcomeFields[7];

            Console.WriteLine($"Подключение успешно! Ваш ID: {playerId}, символ: {symbol}.");
            Console.WriteLine("Ожидание второго игрока...");

            // TCP гарантирует порядок и доставку байтов, но сам по себе не задаёт
            // границы сообщений. Здесь сообщения разделены переводом строки.
            // UDP используется для быстрых игровых команд и обновлений карты.
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            IPEndPoint serverUdp = await ResolveUdpEndpointAsync(host, udpPort);

            using var shutdown = new CancellationTokenSource();
            int gameStarted = 0;
            int gameFinished = 0;
            int disconnected = 0;
            long lastVersion = -1;

            // UDP не требует отдельного TCP-подключения. HELLO сообщает серверу,
            // куда присылать состояние мира; тот же UdpClient будет отправлять ходы.
            byte[] hello = Encoding.UTF8.GetBytes($"HELLO;{playerId};{token}");
            await udp.SendAsync(hello, serverUdp);

            Task tcpReceiver = ReceiveTcpMessagesAsync(reader, playerId,
                () => Interlocked.Exchange(ref gameStarted, 1),
                () => Interlocked.Exchange(ref gameFinished, 1),
                () => Interlocked.Exchange(ref disconnected, 1),
                shutdown.Token);

            Task udpReceiver = ReceiveUdpStatesAsync(udp, serverUdp, playerId, symbol,
                version =>
                {
                    if (version > Interlocked.Read(ref lastVersion))
                    {
                        Interlocked.Exchange(ref lastVersion, version);
                        Interlocked.Exchange(ref gameStarted, 1);
                    }
                },
                shutdown.Token);

            Console.WriteLine("\nУправление: W — вверх, S — вниз, A — влево, D — вправо; Esc — выход.");

            try
            {
                while (Volatile.Read(ref gameFinished) == 0 && Volatile.Read(ref disconnected) == 0)
                {
                    if (Console.KeyAvailable)
                    {
                        ConsoleKey key = Console.ReadKey(intercept: true).Key;

                        if (key == ConsoleKey.Escape)
                            break;

                        if (Volatile.Read(ref gameStarted) == 1)
                        {
                            string? direction = key switch
                            {
                                ConsoleKey.W or ConsoleKey.UpArrow => "UP",
                                ConsoleKey.S or ConsoleKey.DownArrow => "DOWN",
                                ConsoleKey.A or ConsoleKey.LeftArrow => "LEFT",
                                ConsoleKey.D or ConsoleKey.RightArrow => "RIGHT",
                                _ => null
                            };

                            if (direction is not null)
                            {
                                // Клиент отправляет только намерение (направление).
                                // Сервер проверит границы, столкновения и владельца клетки.
                                byte[] command = Encoding.UTF8.GetBytes(
                                    $"MOVE;{playerId};{token};{direction}");
                                await udp.SendAsync(command, serverUdp);
                            }
                        }
                    }

                    // Короткая пауза не даёт циклу постоянно загружать процессор.
                    await Task.Delay(25);
                }
            }
            finally
            {
                shutdown.Cancel();
                try { await Task.WhenAll(tcpReceiver, udpReceiver); }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }

                try { await writer.WriteLineAsync("BYE"); }
                catch (IOException) { }
            }
        }

        private static async Task ReceiveTcpMessagesAsync(
            StreamReader reader,
            int playerId,
            Action onStart,
            Action onFinish,
            Action onDisconnect,
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? message = await reader.ReadLineAsync(cancellationToken);
                    if (message is null)
                    {
                        onDisconnect();
                        lock (ConsoleLock)
                            Console.WriteLine("\nСвязь с сервером закрыта.");
                        return;
                    }

                    string[] fields = message.Split(';');
                    if (fields.Length == 2 && fields[0] == "START")
                    {
                        onStart();
                        lock (ConsoleLock)
                            Console.WriteLine("\nИгра началась! Управляйте клавишами W/A/S/D.");
                    }
                    else if (fields.Length == 2 && fields[0] == "NOTICE")
                    {
                        lock (ConsoleLock)
                            Console.WriteLine($"\n{fields[1]}");
                    }
                    else if (fields.Length >= 4 && fields[0] == "RESULT")
                    {
                        onFinish();
                        lock (ConsoleLock)
                        {
                            Console.WriteLine("\n=== ИГРА ЗАВЕРШЕНА ===");
                            Console.WriteLine(fields[1] == "0"
                                ? "Ничья!"
                                : fields[1] == playerId.ToString()
                                    ? "Вы победили!"
                                    : $"Победитель: {fields[2]}");

                            Console.WriteLine("Результаты:");
                            foreach (string entry in fields[3].Split('~', StringSplitOptions.RemoveEmptyEntries))
                            {
                                string[] result = entry.Split(',');
                                if (result.Length == 3)
                                    Console.WriteLine($"  {result[1]} — {result[2]} клеток");
                            }
                        }
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException)
            {
                onDisconnect();
                lock (ConsoleLock)
                    Console.WriteLine("\nСоединение с сервером потеряно.");
            }
            catch (ObjectDisposedException) { }
        }

        private static async Task ReceiveUdpStatesAsync(
            UdpClient udp,
            IPEndPoint expectedServer,
            int myPlayerId,
            char mySymbol,
            Action<long> onState,
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    UdpReceiveResult packet = await udp.ReceiveAsync(cancellationToken);

                    // Игнорируем датаграммы не от того адреса/порта, куда подключились.
                    if (!packet.RemoteEndPoint.Address.Equals(expectedServer.Address) ||
                        packet.RemoteEndPoint.Port != expectedServer.Port)
                        continue;

                    string message = Encoding.UTF8.GetString(packet.Buffer);
                    if (!GameState.TryParse(message, out GameState? state))
                        continue;

                    // UDP может доставить старый пакет позже нового. Номер версии
                    // помогает не откатывать карту назад при таком переупорядочивании.
                    onState(state.Version);
                    lock (ConsoleLock)
                        GameRenderer.Draw(state, myPlayerId, mySymbol);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException)
            {
                // Потеря UDP не закрывает TCP-сессию; следующая карта может прийти позже.
            }
        }

        private static async Task<IPEndPoint> ResolveUdpEndpointAsync(string host, int port)
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host);
            IPAddress? ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 is null)
                throw new IOException("Для учебного примера нужен доступный IPv4-адрес сервера.");

            return new IPEndPoint(ipv4, port);
        }

        private static bool IsValidName(string name) =>
            name.Length is >= 1 and <= 16 &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }

    internal sealed record PlayerView(int Id, char Symbol, int X, int Y, int Score, bool Active, string Name);

}

