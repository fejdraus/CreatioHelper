using System.Text.RegularExpressions;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

internal static class CleanupTriggerSql
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex Tokens = new(
        "(?<skip>--[^\\r\\n]*|/\\*[\\s\\S]*?\\*/)|(?<literal>N?'(?:[^']|'')*')|(?<name>\\[(?:[^\\]]|\\]\\])+\\]|\"(?:[^\"]|\"\")+\")|(?<word>[\\p{L}_#@][\\p{L}\\p{N}_$#@]*)|(?<symbol>[.(),;=])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal sealed record Link(string Table, string Column, bool Reverse);
    internal sealed record Body(IReadOnlyList<Link> Links, string? Refusal, bool HasDelete = false);
    private sealed record Token(string Text, bool Name, bool Quoted = false);
    private sealed record Source(string Table, string Alias, bool Qualified);
    private sealed record Column(string Table, string Name, bool Qualified = false);

    public static Body Read(string sql)
    {
        var tokens = new List<Token>();
        string? refusal = null;
        int end = 0;
        foreach (Match match in Tokens.Matches(sql))
        {
            if (!string.IsNullOrWhiteSpace(sql[end..match.Index]))
            {
                refusal = "unsupported SQL tokens";
            }
            end = match.Index + match.Length;
            if (match.Groups["skip"].Success)
            {
                continue;
            }
            bool quoted = match.Groups["name"].Success;
            string text = match.Value;
            if (quoted)
            {
                text = text[1..^1].Replace("]]", "]").Replace("\"\"", "\"");
            }
            tokens.Add(new Token(text, quoted || match.Groups["word"].Success, quoted));
        }
        if (!string.IsNullOrWhiteSpace(sql[end..]))
        {
            refusal = "unsupported SQL tokens";
        }

        int start = 0;
        if (tokens.Count > 0 && (Is(tokens[0], "CREATE") || Is(tokens[0], "ALTER")))
        {
            int events = tokens.FindIndex(token => Is(token, "AFTER") || Is(token, "FOR") || Is(token, "INSTEAD"));
            start = events < 0 ? -1 : tokens.FindIndex(events, token => Is(token, "AS")) + 1;
            if (start <= 0)
            {
                return new Body([], "trigger body could not be located");
            }
        }

        var links = new List<Link>();
        bool hasDelete = false;
        for (int index = start; index < tokens.Count;)
        {
            var token = tokens[index];
            if (Is(token, ";") || Is(token, "BEGIN") || Is(token, "END"))
            {
                index++;
                continue;
            }
            if (Is(token, "SET") && index + 2 < tokens.Count && Is(tokens[index + 1], "NOCOUNT") && Is(tokens[index + 2], "ON"))
            {
                index += 3;
                continue;
            }
            if (!Is(token, "DELETE"))
            {
                refusal ??= $"uncovered statement or condition: {token.Text}";
                index++;
                continue;
            }

            int limit = index + 1;
            hasDelete = true;
            while (limit < tokens.Count && !Is(tokens[limit], ";") && !Is(tokens[limit], "END") && !Is(tokens[limit], "DELETE"))
            {
                limit++;
            }
            var link = ReadDelete(tokens.GetRange(index + 1, limit - index - 1));
            if (link is null)
            {
                refusal ??= "DELETE target or predicate could not be resolved exactly";
            }
            else
            {
                links.Add(link);
            }
            index = limit;
        }
        return new Body(links.Distinct().ToList(), refusal ?? (links.Count == 0 ? "no covered DELETE statement" : null), hasDelete);
    }

    public static bool Covers(CleanupTriggerInfo trigger, IReadOnlyList<CleanupPlanStep> steps)
    {
        var body = Read(trigger.Definition);
        return !trigger.IsInsteadOf && body.Refusal is null && body.Links.All(link => Covers(trigger, link, steps));
    }

    public static bool Covers(CleanupTriggerInfo trigger, Link link, IReadOnlyList<CleanupPlanStep> steps)
    {
        return steps.Any(step => Names.Equals(step.Table, link.Table) && Names.Equals(step.ParentTable, trigger.Table)
            && Names.Equals(step.Column, link.Column) && step.FilterColumn is null && step.FilterValue is null
            && (step.RowFilter is null || step.RowFilter.IsEmpty)
            && (link.Reverse
                ? step.Action == CleanupAction.ReverseGarbageCollect && Names.Equals(step.Trigger, trigger.Name)
                : step.Action == CleanupAction.DeleteLinkedRows));
    }

    private static Link? ReadDelete(List<Token> tokens)
    {
        var input = new Input(tokens);
        input.Take("FROM");
        string? target = input.ReadTable();
        bool qualified = input.Qualified;
        if (target is null)
        {
            return null;
        }
        if (input.Take("WHERE"))
        {
            var child = input.ReadColumn();
            if (child is null || (child.Table.Length > 0 && !Names.Equals(child.Table, target))
                || !input.Take("IN") || !input.Take("(") || !input.Take("SELECT"))
            {
                return null;
            }
            var parent = input.ReadColumn();
            if (parent is null || parent.Qualified || !input.Take("FROM"))
            {
                return null;
            }
            var deleted = input.ReadSource();
            if (deleted is null || deleted.Qualified || !Names.Equals(deleted.Table, "deleted")
                || (parent.Table.Length > 0 && !Names.Equals(parent.Table, deleted.Alias) && !Names.Equals(parent.Table, "deleted"))
                || !input.Take(")") || !input.Finished)
            {
                return null;
            }
            return Relate(target, child.Name, parent.Name);
        }
        if (!input.Take("FROM"))
        {
            return null;
        }
        var first = input.ReadSource();
        input.Take("INNER");
        bool comma = input.Take(",");
        if (!comma && !input.Take("JOIN"))
        {
            return null;
        }
        var second = input.ReadSource();
        if (first is null || second is null || !input.Take(comma ? "WHERE" : "ON"))
        {
            return null;
        }
        var left = input.ReadColumn();
        if (left is null || !input.Take("="))
        {
            return null;
        }
        var right = input.ReadColumn();
        if (right is null || !input.Finished)
        {
            return null;
        }
        Source[] sources = [first, second];
        var targets = sources.Where(source => Names.Equals(source.Table, target) || (!qualified && Names.Equals(source.Alias, target))).ToList();
        if (targets.Count != 1 || Names.Equals(targets[0].Table, "deleted"))
        {
            return null;
        }
        var childSource = targets[0];
        var parentSource = sources.Single(source => !ReferenceEquals(source, childSource));
        if (parentSource.Qualified || !Names.Equals(parentSource.Table, "deleted"))
        {
            return null;
        }
        bool PointsAt(Column column, Source source) => column.Table.Length > 0
            && (!column.Qualified || !Names.Equals(source.Table, "deleted"))
            && (Names.Equals(column.Table, source.Table) || (!column.Qualified && Names.Equals(column.Table, source.Alias)));
        if (PointsAt(left, childSource) && PointsAt(right, parentSource))
        {
            return Relate(childSource.Table, left.Name, right.Name);
        }
        return PointsAt(right, childSource) && PointsAt(left, parentSource)
            ? Relate(childSource.Table, right.Name, left.Name) : null;
    }

    private static Link? Relate(string table, string child, string parent)
        => Names.Equals(parent, "Id") ? new Link(table, child, false)
            : Names.Equals(child, "Id") ? new Link(table, parent, true) : null;

    private static bool Is(Token token, string value) => !token.Quoted && Names.Equals(token.Text, value);

    private sealed class Input(List<Token> tokens)
    {
        private int _index;
        public bool Finished => _index == tokens.Count;
        public bool Qualified { get; private set; }
        public bool Take(string value)
        {
            if (_index >= tokens.Count || !Is(tokens[_index], value))
            {
                return false;
            }
            _index++;
            return true;
        }

        private List<string> ReadName()
        {
            var parts = new List<string>();
            do
            {
                if (_index >= tokens.Count || !tokens[_index].Name)
                {
                    return [];
                }
                parts.Add(tokens[_index++].Text);
            }
            while (Take("."));
            return parts;
        }

        public string? ReadTable()
        {
            var parts = ReadName();
            Qualified = parts.Count > 1;
            return parts.Count == 1 ? parts[0] : parts.Count == 2 && Names.Equals(parts[0], "dbo") ? parts[1] : null;
        }

        public Column? ReadColumn()
        {
            var parts = ReadName();
            return parts.Count == 1 ? new Column("", parts[0])
                : parts.Count == 2 ? new Column(parts[0], parts[1])
                : parts.Count == 3 && Names.Equals(parts[0], "dbo") ? new Column(parts[1], parts[2], true) : null;
        }

        public Source? ReadSource()
        {
            string? table = ReadTable();
            bool qualified = Qualified;
            if (table is null)
            {
                return null;
            }
            bool named = Take("AS");
            if (_index < tokens.Count && tokens[_index].Name
                && (named || !new[] { "INNER", "JOIN", "ON", "WHERE" }.Any(word => Is(tokens[_index], word))))
            {
                return new Source(table, tokens[_index++].Text, qualified);
            }
            return named ? null : new Source(table, table, qualified);
        }
    }
}
