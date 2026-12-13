using System.IO;
using System.Text.Json;

namespace Kalkolators;

/// <summary>Problems solved in the Solver, newest first, with their answers.
/// Saved to %AppData%\Kalkolators\history.json so they're still there next time.</summary>
public static class SolverHistory
{
    public sealed record Entry(string Problem, string Answer, DateTime When);

    public const int Max = 200;

    private static List<Entry>? _items;

    public static IReadOnlyList<Entry> Items => _items ??= Load();

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kalkolators", "history.json");

    /// <summary>Adds a solved problem at the top (moving it there if it was already in the list).</summary>
    public static void Add(string problem, string answer)
    {
        var list = (List<Entry>)Items;
        list.RemoveAll(e => e.Problem == problem);
        list.Insert(0, new Entry(problem, answer, DateTime.Now));
        if (list.Count > Max) list.RemoveRange(Max, list.Count - Max);
        Save();
    }

    public static void Remove(Entry entry)
    {
        ((List<Entry>)Items).Remove(entry);
        Save();
    }

    public static void Clear()
    {
        ((List<Entry>)Items).Clear();
        Save();
    }

    private static List<Entry> Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* a broken file just means an empty history */ }
        return new();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_items, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* the history still works for this session */ }
    }
}
