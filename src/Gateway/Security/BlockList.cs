using System.Collections.Concurrent;
using System.Text.Json;

namespace HrPlatform.Gateway.Security;

public sealed record Block(string Ip, string Reason, string By, DateTime CreatedAt, DateTime? Until);

/// <summary>Blocked addresses and the auto-block switch, kept in one small JSON file so they survive a restart.</summary>
public sealed class BlockList
{
    private sealed record Saved(bool AutoBlock, List<Block> Blocks);

    private readonly ConcurrentDictionary<string, Block> _blocks = new();
    private readonly object _file = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private volatile bool _autoBlock;

    public BlockList(string? path, TimeProvider time, ILogger logger)
    {
        (_path, _time, _logger) = (path, time, logger);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path))!;
            _autoBlock = saved.AutoBlock;
            foreach (var block in saved.Blocks) _blocks[block.Ip] = block;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The block list {Path} cannot be read; starting with an empty list", path);
        }
    }

    public bool AutoBlock => _autoBlock;

    public bool IsBlocked(string ip) => _blocks.TryGetValue(ip, out var block) && IsActive(block);

    public IReadOnlyList<Block> Active() => _blocks.Values.Where(IsActive).OrderByDescending(b => b.CreatedAt).ToList();

    /// <param name="minutes">0 means until somebody removes the block.</param>
    public Block Add(string ip, int minutes, string reason, string by)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var block = new Block(ip, reason, by, now, minutes > 0 ? now.AddMinutes(minutes) : null);
        _blocks[ip] = block;
        Save();
        _logger.LogWarning("Blocked {Ip} until {Until} by {By}: {Reason}", ip, block.Until?.ToString("u") ?? "removed", by, reason);
        return block;
    }

    public bool Remove(string ip, string by)
    {
        if (!_blocks.TryRemove(ip, out _)) return false;
        Save();
        _logger.LogWarning("Unblocked {Ip} by {By}", ip, by);
        return true;
    }

    public void SetAutoBlock(bool enabled, string by)
    {
        _autoBlock = enabled;
        Save();
        _logger.LogWarning("Automatic blocking {State} by {By}", enabled ? "on" : "off", by);
    }

    private bool IsActive(Block block) => block.Until is null || block.Until > _time.GetUtcNow().UtcDateTime;

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(_path)) return;
        lock (_file)
        {
            foreach (var old in _blocks.Values.Where(b => !IsActive(b))) _blocks.TryRemove(old.Ip, out _);
            try
            {
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(new Saved(_autoBlock, [.. _blocks.Values])));
                File.Move(_path + ".tmp", _path, overwrite: true);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "The block list could not be saved; it works until the gateway restarts");
            }
        }
    }
}
