using System.Reflection;
using System.Text.Json.Nodes;

namespace SssjServer.Game.Handlers;

/// <summary>Rollback for local activity task/reward mutations, before any notification.</summary>
internal sealed class ActivityMutation : IDisposable
{
    private readonly Player _player;
    private readonly Item[] _items;
    private readonly Girl[] _girls;
    private readonly Dictionary<int,int> _money;
    private readonly Dictionary<uint,int> _tasks;
    private readonly Dictionary<uint, int>? _levels;
    private readonly KeyValuePair<string,JsonNode?>[] _extra;
    private readonly Dictionary<string,JsonNode?> _json;
    private readonly List<(object Target,PropertyInfo Property,object? Value)> _values=new();
    private bool _committed;
    internal ActivityMutation(Player player, bool includeLevels = false)
    {
        _player=player;_items=player.Items.ToArray();_girls=player.Girls.ToArray();
        _money=new(player.Money);_tasks=new(player.Tasks);_extra=player.Extra.ToArray();
        _levels = includeLevels ? new(player.Levels) : null;
        _json=player.Extra.ToDictionary(p=>p.Key,p=>p.Value?.DeepClone());
        Capture(player);foreach(var item in _items)Capture(item);foreach(var girl in _girls)Capture(girl);
    }
    private void Capture(object target)
    {
        foreach(var property in target.GetType().GetProperties().Where(p=>p.CanRead && p.CanWrite && p.GetIndexParameters().Length==0))
            _values.Add((target,property,property.GetValue(target)));
    }
    internal void Commit()=>_committed=true;
    public void Dispose()
    {
        if(_committed)return;
        foreach(var (target,property,value) in _values)property.SetValue(target,value);
        _player.Items.Clear();_player.Items.AddRange(_items);_player.Girls.Clear();_player.Girls.AddRange(_girls);
        _player.Money.Clear();foreach(var pair in _money)_player.Money[pair.Key]=pair.Value;
        _player.Tasks.Clear();foreach(var pair in _tasks)_player.Tasks[pair.Key]=pair.Value;
        if (_levels is not null)
        {
            _player.Levels.Clear();
            foreach (var pair in _levels) _player.Levels.Add(pair.Key, pair.Value);
        }
        _player.Extra.Clear();
        foreach(var pair in _extra)
        {
            // Keep original root identity even when an older handler edited its JSON in place.
            if(pair.Value is JsonObject obj && _json[pair.Key] is JsonObject copy)
            {obj.Clear();foreach(var child in copy)obj[child.Key]=child.Value?.DeepClone();}
            _player.Extra[pair.Key]=pair.Value;
        }
    }
}
