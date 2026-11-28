using System.Text.Json;
using OpenFill.Core.Agent;

namespace OpenFill.JsonAccountImport;

internal sealed record ImportCandidate(string Service, string Login, string Value, int Variant, int Total)
{
    internal string Key => Service + "\n" + Login;
}

internal static class ImportFile
{
    internal static IReadOnlyList<ImportCandidate> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var rows = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : new[] { root };
        var grouped = new Dictionary<string, (string Service, string Login, List<string> Values)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("service", out var service) || service.ValueKind != JsonValueKind.String ||
                !row.TryGetProperty("login", out var login) || login.ValueKind != JsonValueKind.String ||
                !row.TryGetProperty("passwords", out var values) || values.ValueKind != JsonValueKind.Array)
                continue;
            var raw = service.GetString() ?? "";
            var user = (login.GetString() ?? "").Trim();
            var origin = AccountRecordStore.NormalizeService(raw);
            if (origin is null || user.Length == 0 || !Uri.TryCreate(origin, UriKind.Absolute, out var u) || u.UserInfo.Length != 0)
                continue;
            var key = origin + "\n" + user;
            if (!grouped.TryGetValue(key, out var group))
                group = (origin, user, new List<string>());
            foreach (var item in values.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var value = item.GetString() ?? "";
                if (value.Length > 0 && value.Length <= 1280 && !group.Values.Contains(value, StringComparer.Ordinal))
                    group.Values.Add(value);
            }
            grouped[key] = group;
        }
        return grouped.Values.OrderBy(x => x.Service).ThenBy(x => x.Login)
            .SelectMany(x => x.Values.Select((v, i) => new ImportCandidate(x.Service, x.Login, v, i + 1, x.Values.Count))).ToArray();
    }
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test")
        {
            var a = ImportFile.Parse("""[{"service":"example.invalid","login":"test","passwords":["dummy-a","dummy-a","dummy-b"]},{"service":"https://example.invalid","login":"TEST","passwords":["dummy-b"]},{"service":"other.invalid","login":"second","passwords":["dummy-c"]},{"service":"bad","login":"","passwords":["dummy-d"]}]""");
            var b = ImportFile.Parse("""{"service":"example.invalid","login":"test","passwords":["dummy"]}""");
            if (a.Count != 3 || a.Count(x => x.Total == 2) != 2 || b.Count != 1)
                Environment.ExitCode = 1;
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new ImportWindow(args.Length == 1 ? args[0] : null));
    }
}

internal sealed class ImportWindow : Form
{
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false
    };
    private readonly Label info = new() { Dock = DockStyle.Top, Height = 68 };
    private readonly Button apply = new() { Text = "Import checked", Width = 140, Enabled = false };
    private readonly Button reveal = new() { Text = "Show selected variant", Width = 170, Enabled = false };
    private readonly CheckBox overwrite = new() { Text = "Allow replacing existing records", AutoSize = true };
    private List<ImportCandidate> candidates = new();
    private HashSet<string> existing = new(StringComparer.OrdinalIgnoreCase);

    internal ImportWindow(string? initial)
    {
        Text = "OpenFill - local JSON account import";
        Width = 1060; Height = 650; StartPosition = FormStartPosition.CenterScreen;
        grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Import", FillWeight = 12 });
        foreach (var name in new[] { "Website", "Login", "Variant", "Status" })
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, ReadOnly = true });
        grid.Columns[3].FillWeight = 30;
        grid.Columns[4].FillWeight = 48;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48 };
        var open = new Button { Text = "Choose JSON", Width = 125 };
        open.Click += (_, _) => Choose();
        apply.Click += (_, _) => Apply();
        reveal.Click += (_, _) => Reveal();
        buttons.Controls.AddRange(new Control[] { open, apply, reveal, overwrite });
        Controls.Add(grid); Controls.Add(info); Controls.Add(buttons);
        info.Text = "Choose a JSON file exported from your OpenFill installation. Only checked rows are imported locally into Windows Credential Manager. Existing records are not replaced unless explicitly enabled. Select only one variant per account.";
        grid.SelectionChanged += (_, _) => reveal.Enabled = grid.CurrentRow?.Tag is ImportCandidate;
        if (!string.IsNullOrWhiteSpace(initial)) Shown += (_, _) => LoadFile(initial);
    }

    private void Choose()
    {
        using var picker = new OpenFileDialog { Filter = "JSON files (*.json)|*.json", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) == DialogResult.OK) LoadFile(picker.FileName);
    }

    private void LoadFile(string path)
    {
        grid.Rows.Clear(); candidates.Clear(); apply.Enabled = false; overwrite.Checked = false;
        try
        {
            if (new FileInfo(path).Length > 20_000_000) throw new InvalidDataException();
            candidates = ImportFile.Parse(File.ReadAllText(path)).ToList();
            RefreshExisting();
            foreach (var c in candidates)
            {
                var old = existing.Contains(c.Key);
                var index = grid.Rows.Add(!old && c.Total == 1, c.Service, c.Login, $"{c.Variant}/{c.Total}",
                    old ? "Existing - skipped by default" : c.Total > 1 ? "Choose one variant" : "Ready");
                grid.Rows[index].Tag = c;
            }
            info.Text = $"{candidates.Select(c => c.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count()} account(s), {candidates.Count} variant(s). Review the selections before importing.";
            apply.Enabled = candidates.Count > 0;
        }
        catch
        {
            MessageBox.Show(this, "Cannot read the selected JSON or the local account store.", "Import", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RefreshExisting() => existing = ImportedCredentialVault.ListAllMetadata()
        .Select(a => a.Origin + "\n" + a.Login).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void Reveal()
    {
        if (grid.CurrentRow?.Tag is not ImportCandidate c) return;
        MessageBox.Show(this, c.Value, "Local preview - selected variant", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void Apply()
    {
        grid.EndEdit();
        var rows = grid.Rows.Cast<DataGridViewRow>().Where(r => r.Cells[0].Value is true).ToArray();
        if (rows.Length == 0) return;
        var selected = rows.Select(r => (ImportCandidate)r.Tag!).ToArray();
        if (selected.GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
        {
            MessageBox.Show(this, "Select only one variant per account."); return;
        }
        try { RefreshExisting(); }
        catch { MessageBox.Show(this, "Cannot access local account store."); return; }
        if (MessageBox.Show(this, $"Import {selected.Length} selected account(s) on {Environment.MachineName}? Existing records: {(overwrite.Checked ? "replacement allowed" : "skip")}.",
            "Confirm local import", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        int saved = 0, skipped = 0, failed = 0;
        foreach (var row in rows)
        {
            var c = (ImportCandidate)row.Tag!;
            if (existing.Contains(c.Key) && !overwrite.Checked)
            { row.Cells[4].Value = "Skipped - existing"; skipped++; continue; }
            try
            {
                var result = AccountRecordStore.Save(new AccountRecord(c.Service, "", c.Login, c.Value, "task_text", AccountRecord.NowUtc()));
                if (result.Saved) { row.Cells[4].Value = "Saved by OpenFill"; row.Cells[0].Value = false; saved++; existing.Add(c.Key); }
                else { row.Cells[4].Value = "Failed"; failed++; }
            }
            catch { row.Cells[4].Value = "Failed"; failed++; }
        }
        info.Text = $"Saved: {saved}; skipped: {skipped}; failed: {failed}. No account data written to diagnostic logs by this tool.";
        MessageBox.Show(this, info.Text, "Import result");
    }
}
