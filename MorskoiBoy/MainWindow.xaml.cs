using OpenAI.Chat;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MorskoiBoy;

public partial class MainWindow : Window
{
    private const int BoardSize = 6;
    private readonly int[] _shipSizes = [3, 2, 2, 1];
    private readonly Random _random = new();
    private readonly Button[,] _playerButtons = new Button[BoardSize, BoardSize];
    private readonly Button[,] _enemyButtons = new Button[BoardSize, BoardSize];
    private readonly CellState[,] _playerBoard = new CellState[BoardSize, BoardSize];
    private readonly CellState[,] _enemyBoard = new CellState[BoardSize, BoardSize];
    private readonly List<BotShot> _botHistory = [];
    private bool _isPlayerTurn;
    private bool _gameOver;
    private ChatClient? _chatClient;

    public MainWindow()
    {
        InitializeComponent();
        BuildBoards();
        CreateOpenAiClient();
        StartNewGame();
    }

    private void BuildBoards()
    {
        PlayerGrid.Children.Clear();
        EnemyGrid.Children.Clear();

        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                Button playerCell = CreateCellButton();
                _playerButtons[row, col] = playerCell;
                PlayerGrid.Children.Add(playerCell);

                Button enemyCell = CreateCellButton();
                enemyCell.Tag = new Point(row, col);
                enemyCell.Click += EnemyCell_Click;
                _enemyButtons[row, col] = enemyCell;
                EnemyGrid.Children.Add(enemyCell);
            }
        }
    }

    private Button CreateCellButton()
    {
        return new Button
        {
            Style = (Style)FindResource("CellButtonStyle")
        };
    }

    private void CreateOpenAiClient()
    {
        string? apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _chatClient = null;
            return;
        }

        string model = Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.1";
        _chatClient = new ChatClient(model, apiKey);
    }

    private void StartNewGame()
    {
        ClearBoard(_playerBoard);
        ClearBoard(_enemyBoard);
        _botHistory.Clear();
        _gameOver = false;
        _isPlayerTurn = true;

        PlaceFleet(_playerBoard);
        PlaceFleet(_enemyBoard);
        RenderBoards();

        StatusText.Text = _chatClient is null
            ? "Ключ OPENAI_API_KEY не найден. Игра запущена, бот ходит тихой резервной логикой."
            : "Твой ход. OpenAI-бот готов.";
    }

    private static void ClearBoard(CellState[,] board)
    {
        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                board[row, col] = CellState.Empty;
            }
        }
    }

    private void PlaceFleet(CellState[,] board)
    {
        foreach (int shipSize in _shipSizes)
        {
            bool placed = false;

            while (!placed)
            {
                bool horizontal = _random.Next(2) == 0;
                int row = _random.Next(BoardSize);
                int col = _random.Next(BoardSize);

                if (CanPlaceShip(board, row, col, shipSize, horizontal))
                {
                    for (int offset = 0; offset < shipSize; offset++)
                    {
                        int targetRow = row + (horizontal ? 0 : offset);
                        int targetCol = col + (horizontal ? offset : 0);
                        board[targetRow, targetCol] = CellState.Ship;
                    }

                    placed = true;
                }
            }
        }
    }

    private static bool CanPlaceShip(CellState[,] board, int row, int col, int shipSize, bool horizontal)
    {
        int lastRow = row + (horizontal ? 0 : shipSize - 1);
        int lastCol = col + (horizontal ? shipSize - 1 : 0);
        if (lastRow >= BoardSize || lastCol >= BoardSize)
        {
            return false;
        }

        for (int offset = 0; offset < shipSize; offset++)
        {
            int targetRow = row + (horizontal ? 0 : offset);
            int targetCol = col + (horizontal ? offset : 0);
            if (board[targetRow, targetCol] != CellState.Empty)
            {
                return false;
            }
        }

        return true;
    }

    private async void EnemyCell_Click(object sender, RoutedEventArgs e)
    {
        if (_gameOver || !_isPlayerTurn || sender is not Button button || button.Tag is not Point point)
        {
            return;
        }

        int row = (int)point.X;
        int col = (int)point.Y;
        if (_enemyBoard[row, col] is CellState.Hit or CellState.Miss)
        {
            return;
        }

        bool hit = Shoot(_enemyBoard, row, col);
        RenderBoards();

        if (AllShipsDestroyed(_enemyBoard))
        {
            FinishGame("Ты победил!");
            return;
        }

        _isPlayerTurn = false;
        StatusText.Text = hit ? "Попадание! Бот думает..." : "Мимо. Бот думает...";
        SetEnemyGridEnabled(false);

        await Task.Delay(350);
        await MakeBotMoveAsync();
    }

    private async Task MakeBotMoveAsync()
    {
        Point shot = await GetBotShotAsync();
        int row = (int)shot.X;
        int col = (int)shot.Y;

        bool hit = Shoot(_playerBoard, row, col);
        _botHistory.Add(new BotShot(row, col, hit));
        RenderBoards();

        if (AllShipsDestroyed(_playerBoard))
        {
            FinishGame($"Бот победил. Последний выстрел: {ToCellName(row, col)}.");
            return;
        }

        _isPlayerTurn = true;
        SetEnemyGridEnabled(true);
        StatusText.Text = hit
            ? $"Бот попал в {ToCellName(row, col)}. Твой ход."
            : $"Бот промахнулся в {ToCellName(row, col)}. Твой ход.";
    }

    private async Task<Point> GetBotShotAsync()
    {
        if (_chatClient is not null)
        {
            try
            {
                string prompt = CreateBotPrompt();
                ChatCompletion completion = await _chatClient.CompleteChatAsync(prompt);
                string answer = completion.Content.Count > 0 ? completion.Content[0].Text : "";
                Point? aiPoint = TryParseAiPoint(answer);

                if (aiPoint is Point point && IsAvailableShot(_playerBoard, (int)point.X, (int)point.Y))
                {
                    return point;
                }
            }
            catch
            {
                // No popups: the game silently falls back to a local move.
            }
        }

        return GetFallbackShot();
    }

    private string CreateBotPrompt()
    {
        string previousShots = _botHistory.Count == 0
            ? "none"
            : string.Join(", ", _botHistory.Select(s => $"{ToCellName(s.Row, s.Col)}={(s.Hit ? "hit" : "miss")}"));

        string available = string.Join(", ", GetAvailableShots(_playerBoard).Select(p => ToCellName((int)p.X, (int)p.Y)));

        return string.Join(Environment.NewLine,
            "You are the AI opponent in a mini Battleship game.",
            $"Board is {BoardSize}x{BoardSize}. Rows are A-F, columns are 1-6.",
            $"Previous shots: {previousShots}.",
            $"Available shots: {available}.",
            "Choose exactly one available shot. Prefer cells next to previous hits.",
            "Reply only as JSON: {\"row\":0,\"col\":0}",
            "Row and col must be zero-based integers from 0 to 5.");
    }

    private static Point? TryParseAiPoint(string answer)
    {
        try
        {
            int jsonStart = answer.IndexOf('{');
            int jsonEnd = answer.LastIndexOf('}');
            if (jsonStart < 0 || jsonEnd < jsonStart)
            {
                return null;
            }

            string json = answer[jsonStart..(jsonEnd + 1)];
            using JsonDocument document = JsonDocument.Parse(json);
            int row = document.RootElement.GetProperty("row").GetInt32();
            int col = document.RootElement.GetProperty("col").GetInt32();

            return row is >= 0 and < BoardSize && col is >= 0 and < BoardSize
                ? new Point(row, col)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private Point GetFallbackShot()
    {
        List<Point> priorityShots = [];
        foreach (BotShot shot in _botHistory.Where(s => s.Hit))
        {
            foreach (Point neighbor in GetNeighbors(shot.Row, shot.Col))
            {
                if (IsAvailableShot(_playerBoard, (int)neighbor.X, (int)neighbor.Y))
                {
                    priorityShots.Add(neighbor);
                }
            }
        }

        if (priorityShots.Count > 0)
        {
            return priorityShots[_random.Next(priorityShots.Count)];
        }

        List<Point> availableShots = GetAvailableShots(_playerBoard).ToList();
        return availableShots[_random.Next(availableShots.Count)];
    }

    private static IEnumerable<Point> GetNeighbors(int row, int col)
    {
        int[][] directions = [[-1, 0], [1, 0], [0, -1], [0, 1]];
        foreach (int[] direction in directions)
        {
            int nextRow = row + direction[0];
            int nextCol = col + direction[1];

            if (nextRow is >= 0 and < BoardSize && nextCol is >= 0 and < BoardSize)
            {
                yield return new Point(nextRow, nextCol);
            }
        }
    }

    private static IEnumerable<Point> GetAvailableShots(CellState[,] board)
    {
        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                if (IsAvailableShot(board, row, col))
                {
                    yield return new Point(row, col);
                }
            }
        }
    }

    private static bool IsAvailableShot(CellState[,] board, int row, int col)
    {
        return row is >= 0 and < BoardSize
            && col is >= 0 and < BoardSize
            && board[row, col] is CellState.Empty or CellState.Ship;
    }

    private static bool Shoot(CellState[,] board, int row, int col)
    {
        if (board[row, col] == CellState.Ship)
        {
            board[row, col] = CellState.Hit;
            return true;
        }

        board[row, col] = CellState.Miss;
        return false;
    }

    private void RenderBoards()
    {
        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                RenderPlayerCell(row, col);
                RenderEnemyCell(row, col);
            }
        }
    }

    private void RenderPlayerCell(int row, int col)
    {
        Button button = _playerButtons[row, col];
        button.IsEnabled = false;

        switch (_playerBoard[row, col])
        {
            case CellState.Ship:
                SetCell(button, "■", "#D7ECFF", "#396E9F");
                break;
            case CellState.Hit:
                SetCell(button, "X", "#FFD6D6", "#B00020");
                break;
            case CellState.Miss:
                SetCell(button, "•", "#EFEFEF", "#666");
                break;
            default:
                SetCell(button, "", "White", "#777");
                break;
        }
    }

    private void RenderEnemyCell(int row, int col)
    {
        Button button = _enemyButtons[row, col];

        switch (_enemyBoard[row, col])
        {
            case CellState.Hit:
                SetCell(button, "X", "#FFD6D6", "#B00020");
                button.IsEnabled = false;
                break;
            case CellState.Miss:
                SetCell(button, "•", "#EFEFEF", "#666");
                button.IsEnabled = false;
                break;
            default:
                SetCell(button, "", "White", "#777");
                button.IsEnabled = _isPlayerTurn && !_gameOver;
                break;
        }
    }

    private static void SetCell(Button button, string text, string background, string foreground)
    {
        button.Content = text;
        button.Background = (Brush)new BrushConverter().ConvertFromString(background)!;
        button.Foreground = (Brush)new BrushConverter().ConvertFromString(foreground)!;
    }

    private static bool AllShipsDestroyed(CellState[,] board)
    {
        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                if (board[row, col] == CellState.Ship)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void SetEnemyGridEnabled(bool enabled)
    {
        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                if (_enemyBoard[row, col] is CellState.Empty or CellState.Ship)
                {
                    _enemyButtons[row, col].IsEnabled = enabled && !_gameOver;
                }
            }
        }
    }

    private void FinishGame(string message)
    {
        _gameOver = true;
        _isPlayerTurn = false;
        SetEnemyGridEnabled(false);
        RevealEnemyShips();
        StatusText.Text = $"{message} Нажми \"Новая игра\", чтобы начать заново.";
    }

    private void RevealEnemyShips()
    {
        for (int row = 0; row < BoardSize; row++)
        {
            for (int col = 0; col < BoardSize; col++)
            {
                if (_enemyBoard[row, col] == CellState.Ship)
                {
                    SetCell(_enemyButtons[row, col], "■", "#D7ECFF", "#396E9F");
                }
            }
        }
    }

    private static string ToCellName(int row, int col)
    {
        return $"{(char)('A' + row)}{col + 1}";
    }

    private void NewGame_Click(object sender, RoutedEventArgs e)
    {
        StartNewGame();
    }

    private enum CellState
    {
        Empty,
        Ship,
        Hit,
        Miss
    }

    private sealed record BotShot(int Row, int Col, bool Hit);
}
