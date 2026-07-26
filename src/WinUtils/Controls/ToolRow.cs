using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WinUtils.Services;

namespace WinUtils.Controls;

public static class ToolRow
{
    public static async Task<int> ScanAsync(
        Func<List<RemediationCheck>> scan,
        TextBlock status,
        ItemsControl list,
        Border results,
        string cleanText,
        string verb = "change")
    {
        List<RemediationCheck> checks;
        try
        {
            checks = await Task.Run(scan);
        }
        catch (Exception e)
        {
            status.Text = $"Scan failed — {e.Message}";
            results.Visibility = Visibility.Collapsed;
            return 0;
        }

        var findings = checks.Where(c => c.State is CheckState.NeedsChange or CheckState.Error).ToList();
        list.ItemsSource = findings;
        results.Visibility = findings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var need = findings.Count(c => c.State == CheckState.NeedsChange);
        var errors = findings.Count - need;
        status.Text = findings.Count == 0
            ? cleanText
            : errors > 0
                ? $"{Plural(need, "item")} to {verb} · {Plural(errors, "check")} failed"
                : $"{Plural(need, "item")} to {verb}";
        return need;
    }

    public static string Plural(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
}
