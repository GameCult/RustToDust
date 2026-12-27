using System;
using System.Collections.Generic;
using System.Linq;

namespace RustToDust.Client;

public enum DebugConsoleLineKind
{
    Echo,
    Info,
    Warn,
    Error
}

public readonly record struct DebugConsoleLogLine(DebugConsoleLineKind Kind, string Text);

public readonly record struct DebugConsoleCompletionResult(
    string Text,
    IReadOnlyList<string> Candidates,
    bool Changed);

public interface IFireworksConsoleBridge
{
    string PlayTrack(string path);
    string StartDemo();
    string Stop();
    string GetStatus();
}

public sealed class DebugConsoleCommandSpec
{
    public DebugConsoleCommandSpec(
        string name,
        string usage,
        string summary,
        Action<DebugConsoleEngine, IReadOnlyList<string>> handler,
        IReadOnlyList<string>? subcommands = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Command name cannot be empty.", nameof(name));
        }

        Name = name.Trim().ToLowerInvariant();
        Usage = string.IsNullOrWhiteSpace(usage) ? Name : usage.Trim();
        Summary = summary?.Trim() ?? string.Empty;
        Handler = handler ?? throw new ArgumentNullException(nameof(handler));
        Subcommands = subcommands is null
            ? Array.Empty<string>()
            : subcommands
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    public string Name { get; }
    public string Usage { get; }
    public string Summary { get; }
    public Action<DebugConsoleEngine, IReadOnlyList<string>> Handler { get; }
    public IReadOnlyList<string> Subcommands { get; }
}

public sealed class DebugConsoleEngine
{
    public const int DefaultMaxLogLines = 400;
    public const int DefaultMaxHistory = 128;

    private readonly Dictionary<string, DebugConsoleCommandSpec> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DebugConsoleLogLine> _lines = new();
    private readonly List<string> _history = new();
    private readonly int _maxLogLines;
    private readonly int _maxHistory;

    private int _historyIndex = -1;
    private string _historyDraft = string.Empty;

    public DebugConsoleEngine(
        int maxLogLines = DefaultMaxLogLines,
        int maxHistory = DefaultMaxHistory,
        bool registerBuiltInHelp = true)
    {
        _maxLogLines = Math.Max(16, maxLogLines);
        _maxHistory = Math.Max(8, maxHistory);

        if (registerBuiltInHelp)
        {
            Register(new DebugConsoleCommandSpec(
                "help",
                "help [command]",
                "List registered commands or inspect usage for one command.",
                HandleHelp));
        }
    }

    public event Action<DebugConsoleLogLine>? LineAppended;
    public event Action? LogCleared;

    public IReadOnlyList<DebugConsoleLogLine> Lines => _lines;
    public IReadOnlyList<string> History => _history;
    public IReadOnlyCollection<DebugConsoleCommandSpec> Commands => _commands.Values;

    public void Register(DebugConsoleCommandSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        _commands[spec.Name] = spec;
    }

    public bool TryGetCommand(string name, out DebugConsoleCommandSpec? spec)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            spec = null;
            return false;
        }
        return _commands.TryGetValue(name.Trim(), out spec);
    }

    public void PrintLine(DebugConsoleLineKind kind, string text)
    {
        var entry = new DebugConsoleLogLine(kind, text ?? string.Empty);
        _lines.Add(entry);
        if (_lines.Count > _maxLogLines)
        {
            int excess = _lines.Count - _maxLogLines;
            _lines.RemoveRange(0, excess);
        }
        LineAppended?.Invoke(entry);
    }

    public void Echo(string text) => PrintLine(DebugConsoleLineKind.Echo, text);
    public void Info(string text) => PrintLine(DebugConsoleLineKind.Info, text);
    public void Warn(string text) => PrintLine(DebugConsoleLineKind.Warn, text);
    public void Error(string text) => PrintLine(DebugConsoleLineKind.Error, text);

    public void ClearLog()
    {
        _lines.Clear();
        LogCleared?.Invoke();
    }

    public bool ExecuteLine(string? rawLine)
    {
        string trimmed = rawLine?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return false;
        }

        AddHistory(trimmed);
        ResetHistoryCursor();
        Echo($"> {trimmed}");

        List<string> tokens = Tokenize(trimmed);
        if (tokens.Count == 0)
        {
            return false;
        }

        string cmdName = tokens[0];
        if (!_commands.TryGetValue(cmdName, out DebugConsoleCommandSpec? spec))
        {
            Error($"Unknown command '{cmdName}'. Type 'help' for available commands.");
            return false;
        }

        string[] args = tokens.Count > 1 ? tokens.GetRange(1, tokens.Count - 1).ToArray() : Array.Empty<string>();
        try
        {
            spec.Handler(this, args);
            return true;
        }
        catch (Exception ex)
        {
            Error($"Command '{spec.Name}' failed: {ex.Message}");
            return false;
        }
    }

    public void AddHistory(string command)
    {
        string trimmed = command?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return;
        }

        if (_history.Count > 0 && string.Equals(_history[^1], trimmed, StringComparison.Ordinal))
        {
            return;
        }

        _history.Add(trimmed);
        if (_history.Count > _maxHistory)
        {
            _history.RemoveAt(0);
        }
    }

    public void ResetHistoryCursor()
    {
        _historyIndex = -1;
        _historyDraft = string.Empty;
    }

    public string HistoryUp(string currentInput)
    {
        if (_history.Count == 0)
        {
            return currentInput ?? string.Empty;
        }

        if (_historyIndex < 0)
        {
            _historyDraft = currentInput ?? string.Empty;
            _historyIndex = _history.Count - 1;
        }
        else if (_historyIndex > 0)
        {
            _historyIndex--;
        }

        return _history[_historyIndex];
    }

    public string HistoryDown(string currentInput)
    {
        if (_historyIndex < 0)
        {
            return currentInput ?? string.Empty;
        }

        if (_historyIndex < _history.Count - 1)
        {
            _historyIndex++;
            return _history[_historyIndex];
        }

        string restored = _historyDraft;
        ResetHistoryCursor();
        return restored;
    }

    public DebugConsoleCompletionResult Complete(string? input)
    {
        string raw = input ?? string.Empty;
        bool hasTrailingSpace = raw.Length > 0 && char.IsWhiteSpace(raw[^1]);
        List<string> tokens = Tokenize(raw);

        if (tokens.Count == 0 || (tokens.Count == 1 && !hasTrailingSpace))
        {
            string prefix = tokens.Count == 1 ? tokens[0] : string.Empty;
            string[] matches = _commands.Keys
                .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (matches.Length == 0)
            {
                return new DebugConsoleCompletionResult(raw, Array.Empty<string>(), false);
            }

            if (matches.Length == 1)
            {
                string next = matches[0] + " ";
                return new DebugConsoleCompletionResult(next, matches, !string.Equals(raw, next, StringComparison.Ordinal));
            }

            string lcp = LongestCommonPrefix(matches);
            return new DebugConsoleCompletionResult(lcp, matches, !string.Equals(raw, lcp, StringComparison.Ordinal));
        }

        string cmdName = tokens[0];
        if (!_commands.TryGetValue(cmdName, out DebugConsoleCommandSpec? spec))
        {
            return new DebugConsoleCompletionResult(raw, Array.Empty<string>(), false);
        }

        if (tokens.Count == 1 && hasTrailingSpace)
        {
            IReadOnlyList<string> subMatches = spec.Subcommands
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (subMatches.Count == 0)
            {
                return new DebugConsoleCompletionResult(raw, Array.Empty<string>(), false);
            }
            if (subMatches.Count == 1)
            {
                string next = $"{spec.Name} {subMatches[0]}";
                return new DebugConsoleCompletionResult(next, subMatches, !string.Equals(raw, next, StringComparison.Ordinal));
            }
            return new DebugConsoleCompletionResult(raw, subMatches, false);
        }

        if (tokens.Count == 2 && !hasTrailingSpace)
        {
            string prefix = tokens[1];
            string[] subMatches = spec.Subcommands
                .Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (subMatches.Length == 0)
            {
                return new DebugConsoleCompletionResult(raw, Array.Empty<string>(), false);
            }

            if (subMatches.Length == 1)
            {
                string next = $"{spec.Name} {subMatches[0]}";
                return new DebugConsoleCompletionResult(next, subMatches, !string.Equals(raw, next, StringComparison.Ordinal));
            }

            string lcp = LongestCommonPrefix(subMatches);
            string nextPrefix = $"{spec.Name} {lcp}";
            return new DebugConsoleCompletionResult(nextPrefix, subMatches, !string.Equals(raw, nextPrefix, StringComparison.Ordinal));
        }

        return new DebugConsoleCompletionResult(raw, Array.Empty<string>(), false);
    }

    public static List<string> Tokenize(string? line)
    {
        var tokens = new List<string>();
        if (string.IsNullOrEmpty(line))
        {
            return tokens;
        }

        var current = new System.Text.StringBuilder();
        bool inToken = false;
        char activeQuote = '\0';

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];

            if (activeQuote != '\0')
            {
                if (ch == '\\' && i + 1 < line.Length)
                {
                    char next = line[i + 1];
                    if (next == activeQuote || next == '\\')
                    {
                        current.Append(next);
                        i++;
                        continue;
                    }
                }

                if (ch == activeQuote)
                {
                    activeQuote = '\0';
                    continue;
                }

                current.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                activeQuote = ch;
                inToken = true;
                continue;
            }

            if (ch == '\\' && i + 1 < line.Length && (line[i + 1] is '"' or '\''))
            {
                current.Append(line[i + 1]);
                inToken = true;
                i++;
                continue;
            }

            current.Append(ch);
            inToken = true;
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    public static void DispatchFireworksCommand(
        DebugConsoleEngine console,
        IReadOnlyList<string> args,
        IFireworksConsoleBridge? bridge)
    {
        ArgumentNullException.ThrowIfNull(console);
        if (bridge is null)
        {
            console.Warn("Fireworks bridge is not registered yet (audio/pyro subsystem unavailable).");
            return;
        }

        string sub = args.Count > 0 ? args[0].Trim().ToLowerInvariant() : "status";
        switch (sub)
        {
            case "play":
            {
                if (args.Count < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    console.Error("Usage: fireworks play \"<audio-file-path>\"");
                    return;
                }
                string path = args[1];
                string result = bridge.PlayTrack(path);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    console.Info(result);
                }
                return;
            }
            case "demo":
            {
                string result = bridge.StartDemo();
                if (!string.IsNullOrWhiteSpace(result))
                {
                    console.Info(result);
                }
                return;
            }
            case "stop":
            {
                string result = bridge.Stop();
                if (!string.IsNullOrWhiteSpace(result))
                {
                    console.Info(result);
                }
                return;
            }
            case "status":
            {
                string result = bridge.GetStatus();
                if (!string.IsNullOrWhiteSpace(result))
                {
                    console.Info(result);
                }
                return;
            }
            default:
                console.Error($"Unknown fireworks subcommand '{sub}'. Usage: fireworks <play <path>|demo|stop|status>");
                return;
        }
    }

    private void HandleHelp(DebugConsoleEngine console, IReadOnlyList<string> args)
    {
        if (args.Count > 0)
        {
            string query = args[0];
            if (_commands.TryGetValue(query, out DebugConsoleCommandSpec? spec))
            {
                console.Info($"{spec.Usage} — {spec.Summary}");
                if (spec.Subcommands.Count > 0)
                {
                    console.Info($"  subcommands: {string.Join(", ", spec.Subcommands)}");
                }
                return;
            }
            console.Error($"Unknown command '{query}'. Type 'help' for available commands.");
            return;
        }

        console.Info("Commands:");
        foreach (DebugConsoleCommandSpec spec in _commands.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            console.Info($"  {spec.Usage,-46} {spec.Summary}");
        }
    }

    private static string LongestCommonPrefix(IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            return string.Empty;
        }

        string first = items[0];
        int prefixLen = first.Length;
        for (int i = 1; i < items.Count; i++)
        {
            string other = items[i];
            int max = Math.Min(prefixLen, other.Length);
            int k = 0;
            while (k < max && char.ToLowerInvariant(first[k]) == char.ToLowerInvariant(other[k]))
            {
                k++;
            }
            prefixLen = k;
            if (prefixLen == 0)
            {
                break;
            }
        }

        return first.Substring(0, prefixLen);
    }
}
