namespace GameClient
{
    internal static class GameRenderer
    {
        public static void Draw(GameState state, int myPlayerId, char mySymbol)
        {
            Console.Clear();
            Console.WriteLine("=== TERRITORY GAME ===");
            Console.WriteLine($"Ваш игрок: {mySymbol} (ID {myPlayerId})");
            Console.WriteLine($"Состояние: {state.Phase}    Время по последнему серверному обновлению: {TimeSpan.FromSeconds(state.SecondsLeft):mm\\:ss}");
            Console.WriteLine();

            for (int y = 0; y < 10; y++)
            {
                for (int x = 0; x < 20; x++)
                {
                    PlayerView? occupant = state.Players.FirstOrDefault(p =>
                        p.Active && p.X == x && p.Y == y);

                    if (occupant is not null)
                        Console.Write(char.ToLowerInvariant(occupant.Symbol));
                    else
                        Console.Write(state.Owners[y * 20 + x]);
                }
                Console.WriteLine();
            }

            Console.WriteLine("\nТерритория:");
            foreach (PlayerView player in state.Players)
            {
                string status = player.Active ? "" : " (отключён)";
                Console.WriteLine($"{player.Symbol} — {player.Name}: {player.Score} клеток{status}");
            }

            Console.WriteLine("\nW/A/S/D или стрелки — движение; Esc — выход.");
            if (state.Phase == "FINISHED")
                Console.WriteLine(state.WinnerId == 0 ? "Итог: ничья." : $"Победитель ID: {state.WinnerId}");
        }
    }
}
