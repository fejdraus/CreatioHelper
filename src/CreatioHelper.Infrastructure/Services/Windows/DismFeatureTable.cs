namespace CreatioHelper.Infrastructure.Services.Windows;

public static class DismFeatureTable
{
    public static HashSet<string> ReadEnabled(string? output)
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(output))
        {
            return enabled;
        }

        foreach (var line in output.Split('\n'))
        {
            var separator = line.IndexOf('|');
            if (separator <= 0)
            {
                continue;
            }

            var name = line[..separator].Trim();
            var state = line[(separator + 1)..].Trim();

            if (name.Length == 0 || name[0] == '-')
            {
                continue;
            }

            if (string.Equals(state, "Enabled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "Enable Pending", StringComparison.OrdinalIgnoreCase))
            {
                enabled.Add(name);
            }
        }

        return enabled;
    }
}
