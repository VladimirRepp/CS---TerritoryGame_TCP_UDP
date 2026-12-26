namespace GameClient
{
    /// <summary>
    /// Разбор текстового UDP-снимка мира.
    /// У каждого пакета простая структура, разделённая символами ';', '~' и ','.
    /// Имена ограничены допустимыми символами, чтобы разделители не конфликтовали.
    /// </summary>
    internal sealed class GameState
    {
        public long Version { get; private init; }
        public string Phase { get; private init; } = "";
        public int SecondsLeft { get; private init; }
        public int WinnerId { get; private init; }
        public string Owners { get; private init; } = "";
        public List<PlayerView> Players { get; } = new();

        public static bool TryParse(string message, out GameState? state)
        {
            state = null;
            string[] fields = message.Split(';', 7);

            if (fields.Length != 7 || fields[0] != "STATE" ||
                !long.TryParse(fields[1], out long version) ||
                !int.TryParse(fields[3], out int seconds) ||
                !int.TryParse(fields[4], out int winner) ||
                fields[5].Length != 200)
                return false;

            var parsed = new GameState
            {
                Version = version,
                Phase = fields[2],
                SecondsLeft = seconds,
                WinnerId = winner,
                Owners = fields[5]
            };

            foreach (string entry in fields[6].Split('~', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] p = entry.Split(',');
                if (p.Length != 7 ||
                    !int.TryParse(p[0], out int id) ||
                    !char.TryParse(p[1], out char symbol) ||
                    !int.TryParse(p[2], out int x) ||
                    !int.TryParse(p[3], out int y) ||
                    !int.TryParse(p[4], out int score) ||
                    !int.TryParse(p[5], out int active) ||
                    x is < 0 or >= 20 || y is < 0 or >= 10)
                    return false;

                parsed.Players.Add(new PlayerView(id, symbol, x, y, score, active == 1, p[6]));
            }

            state = parsed;
            return true;
        }
    }
}
