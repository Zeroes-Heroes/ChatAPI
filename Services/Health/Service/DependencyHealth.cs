using Services.Health.Interface;

namespace Services.Health.Service;

/// <summary>See <see cref="IDependencyHealth"/>. Nothing is healthy until the first probe has run, so a starting replica is not ready before it has seen its database.</summary>
public sealed class DependencyHealth : IDependencyHealth
{
	private volatile bool _postgres;
	private volatile bool _live;
	private volatile bool _draining;

	public bool IsReady => _postgres && !_draining;

	public bool IsLiveAvailable => _live && !_draining;

	public bool IsDraining => _draining;

	public void Report(bool postgres, bool redis, bool broker)
	{
		_postgres = postgres;
		_live = redis && broker;
	}

	/// <summary>One-way: a draining replica stays out of rotation until it is restarted.</summary>
	public void BeginDraining() => _draining = true;
}
