namespace SharpAgent.Agent;

sealed class DesktopProgress
{
    internal const int WarnAfter = 3;
    static readonly Regex ElementNumbers = new(@"(?m)^([ \t]*)#\d+(?= )");
    static readonly Regex ErrorNumbers = new(@"#\d+");
    readonly Dictionary<string, (string State, int Count)> _observations = [];
    readonly HashSet<string> _actions = [];
    (string Action, string? Window, string Error) _failure;
    int _failures;

    internal static bool IsObservation(string? action) => action is "tree" or "windows" or "screenshot" or "ocr";

    internal int Observe(ToolCallEvent call, ToolOutcome outcome)
    {
        var args = ParseObject(call.ArgumentsJson);
        var action = Str(args?["action"]) ?? "";
        var firstLine = outcome.Output.Split('\n', 2)[0];
        if (outcome.IsError)
        {
            var failure = (action, Str(args?["window"]), ErrorNumbers.Replace(firstLine, "#"));
            if (_failure != failure) (_failure, _failures) = (failure, 0);
            return ++_failures;
        }
        if (!IsObservation(action))
        {
            if (_failure.Action == action) _failures = 0;
            if (action is "launch" or "close" or "click" or "type" or "keys" or "scroll")
            {
                if (_actions.Count >= 64) _actions.Clear();
                if (Str(args?["element"]) is { } element) args!["element"] = ErrorNumbers.Replace(element, "#");
                if (_actions.Add(args?.ToJsonString(Compact) ?? call.ArgumentsJson)) _observations.Clear();
            }
            return 0;
        }
        var state = action switch
        {
            "tree" => ElementNumbers.Replace(outcome.Output.Split("\nБольше нет в дереве окна:", 2, StringSplitOptions.None)[0], "$1#"),
            "screenshot" => firstLine,
            _ => outcome.Output,
        };
        var previous = _observations.GetValueOrDefault(action);
        bool same = previous.State == state;
        if (!same && previous.State != null)
        {
            _failures = 0;
            _actions.Clear();
        }
        int count = same ? previous.Count + 1 : 1;
        _observations[action] = (state, count);
        return count;
    }
}
