using System.Collections.Concurrent;
using StackExchange.Redis;

namespace LootBase.Infrastructure.Coordination;

// Mutual exclusion across every running API instance - for work that must
// happen once, not once per instance (rotating the Steam refresh token,
// fetching the Skinport catalog). Non-blocking: null means someone else holds
// it right now. The lease is a safety net for a crashed holder; dispose the
// result to release early
public interface IDistributedLock
{
    Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan lease);
}

public sealed class RedisDistributedLock(IConnectionMultiplexer redis) : IDistributedLock
{
    // Only delete the key if it still holds our token - after an expired
    // lease another instance may own it by now
    private const string ReleaseScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan lease)
    {
        var database = redis.GetDatabase();
        var key = new RedisKey($"lootbase:lock:{name}");
        var token = new RedisValue(Guid.NewGuid().ToString("N"));

        return await database.StringSetAsync(key, token, lease, When.NotExists)
            ? new Releaser(database, key, token)
            : null;
    }

    private sealed class Releaser(IDatabase database, RedisKey key, RedisValue token) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() =>
            await database.ScriptEvaluateAsync(ReleaseScript, [key], [token]);
    }
}

// No Redis configured means a single dev instance - a local lock is enough
public sealed class InProcessDistributedLock : IDistributedLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan lease)
    {
        var gate = gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        return await gate.WaitAsync(0) ? new Releaser(gate) : null;
    }

    private sealed class Releaser(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
