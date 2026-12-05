using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using WinNotch.Models;

namespace WinNotch.Services;

/// <summary>
/// Offline to-do list persisted to %AppData%\WinNotch\todos.json.
/// Every mutation is written atomically so a crash cannot corrupt the list.
/// </summary>
public class TodoService
{
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinNotch");
    private static readonly string FilePath = Path.Combine(DataDir, "todo.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ObservableCollection<TodoItem> Items { get; } = new();

    /// <summary>Raised when items are added, removed, edited or checked off.</summary>
    public event Action? Changed;

    public int DoneCount => Items.Count(item => item.IsDone);
    public int TotalCount => Items.Count;
    public bool HasItems => Items.Count > 0;

    public TodoService()
    {
        Load();
    }

    public void Add(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;

        var item = new TodoItem { Text = text };
        item.PropertyChanged += OnItemChanged;
        Items.Add(item);
        Persist();
    }

    public void Update(TodoItem item, string text)
    {
        text = text.Trim();
        if (text.Length == 0 || item.Text == text) return;

        item.Text = text;
        Persist();
    }

    public void Remove(TodoItem item)
    {
        if (!Items.Contains(item)) return;
        item.PropertyChanged -= OnItemChanged;
        Items.Remove(item);
        Persist();
    }

    public void ClearDone()
    {
        foreach (var item in Items.Where(i => i.IsDone).ToList())
        {
            item.PropertyChanged -= OnItemChanged;
            Items.Remove(item);
        }
        Persist();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TodoItem.IsDone) or nameof(TodoItem.Text))
            Persist();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;

            var json = File.ReadAllText(FilePath);
            var items = JsonSerializer.Deserialize<ObservableCollection<TodoItem>>(json, JsonOptions);
            if (items == null) return;

            foreach (var item in items)
            {
                item.PropertyChanged += OnItemChanged;
                Items.Add(item);
            }
        }
        catch
        {
            // A corrupt file should never block startup — start with an empty list.
        }
    }

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var json = JsonSerializer.Serialize(Items, JsonOptions);
            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            // Offline tool: never surface a storage failure as a crash.
        }
        finally
        {
            Changed?.Invoke();
        }
    }
}
