namespace Skyline.DataMiner.Solutions.MediaOps.Live.Tools
{
	using System;
	using System.Collections.Generic;
	using System.Diagnostics;
	using System.Linq;
	using System.Security.Cryptography;
	using System.Text;

	using Microsoft.Extensions.Logging.Abstractions;

	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Locking;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Unlocking;
	using Skyline.DataMiner.Net;

	/// <summary>
	/// Provides cluster-wide leases for node phases and event operations.
	/// Backed by a lock on the <see cref="LockManagerElementName"/> element. The lock is a lease: it is released automatically
	/// when the owner does not release it in time, for example because its agent went down.
	/// The Lock Manager keeps locks in memory, so a restart loses them; the lease does not fence an earlier owner.
	/// </summary>
	internal sealed class PhaseExecutionGuard : IDisposable
	{
		/// <summary>
		/// Name of the Skyline Lock Manager element that is used to take cluster-wide locks.
		/// </summary>
		internal const string LockManagerElementName = "MOL Lock Manager";

		// The lease is intended to outlive the script timeout; the Lock Manager does not fence an execution that outlives it.
		internal static readonly TimeSpan LeaseMargin = TimeSpan.FromMinutes(1);

		// Avoid releasing close to expiry, although an arbitrarily delayed unlock can still reach a successor's lease.
		internal static readonly TimeSpan ReleaseMargin = TimeSpan.FromSeconds(5);

		private readonly IPhaseLocks _locks;
		private readonly string _lockId;
		private readonly string _owner;
		private readonly TimeSpan _releasableFor;
		private readonly Stopwatch _held;
		private readonly Action<string> _log;
		private bool _disposed;

		private PhaseExecutionGuard(IPhaseLocks locks, string lockId, string owner, TimeSpan releasableFor, Stopwatch held, Action<string> log)
		{
			_locks = locks;
			_lockId = lockId;
			_owner = owner;
			_releasableFor = releasableFor;
			_held = held;
			_log = log;
		}

		/// <summary>
		/// Locks used for a simulated DataMiner System (unit tests), which has no Lock Manager element.
		/// </summary>
		internal static InMemoryPhaseLocks InMemoryLocks { get; } = new InMemoryPhaseLocks();

		/// <summary>
		/// Tries to take ownership of the phases of the node, without waiting.
		/// </summary>
		/// <returns><see langword="false"/> when another execution currently owns them.</returns>
		/// <exception cref="InvalidOperationException">The Lock Manager element could not be reached.</exception>
		internal static bool TryAcquire(IConnection connection, TimeSpan timeout, Action<string> log, Guid jobInfoId, Guid eventId, string nodeId, out PhaseExecutionGuard guard)
		{
			if (String.IsNullOrEmpty(nodeId))
			{
				throw new ArgumentException($"'{nameof(nodeId)}' cannot be null or empty.", nameof(nodeId));
			}

			// Only a simulated system gets process-wide locks. Anything else must reach the Lock Manager: without it, nodes are not protected across agents.
			IPhaseLocks locks = connection is ISimulatedConnection
				? InMemoryLocks
				: (IPhaseLocks)new LockManagerPhaseLocks(connection);

			TimeSpan lease = (timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero) + LeaseMargin;

			return TryAcquire(locks, GetName(jobInfoId, eventId, nodeId), lease, out guard, ReleaseMargin, log);
		}

		internal static bool TryAcquireEvent(IConnection connection, TimeSpan timeout, Action<string> log, Guid eventId, out PhaseExecutionGuard guard)
			=> TryAcquireEvent(connection, timeout, log, eventId, "OrchestrationEvents", out guard);

		internal static bool TryAcquireEvent(IConnection connection, TimeSpan timeout, Action<string> log, Guid eventId, string operation, out PhaseExecutionGuard guard, TimeSpan? wait = null)
		{
			if (eventId == Guid.Empty)
			{
				throw new ArgumentException("The event ID cannot be empty.", nameof(eventId));
			}

			IPhaseLocks locks = connection is ISimulatedConnection
				? InMemoryLocks
				: (IPhaseLocks)new LockManagerPhaseLocks(connection, wait);
			TimeSpan lease = (timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero) + LeaseMargin;
			return TryAcquire(locks, $"MediaOpsLive.{operation}.{eventId:N}", lease, out guard, ReleaseMargin, log);
		}

		/// <param name="locks">The locks to take the lock on. Disposed with the guard, or immediately when the lock is not granted.</param>
		/// <param name="lockId">The ID of the lock.</param>
		/// <param name="lease">The time after which the lock is released automatically.</param>
		/// <param name="guard">The guard that releases the lock, or <see langword="null"/> when the lock was not granted.</param>
		/// <param name="releaseMargin">How long before the end of the lease the guard stops releasing the lock itself.</param>
		/// <param name="log">Receives the problems that occur while releasing the lock.</param>
		internal static bool TryAcquire(IPhaseLocks locks, string lockId, TimeSpan lease, out PhaseExecutionGuard guard, TimeSpan? releaseMargin = null, Action<string> log = null)
		{
			string owner = Guid.NewGuid().ToString("N");

			// Started before the request, so the lease never ends later for the guard than it does for the locks.
			Stopwatch held = Stopwatch.StartNew();
			bool acquired;

			try
			{
				acquired = locks.TryLock(lockId, owner, lease);
			}
			catch
			{
				locks.Dispose();
				throw;
			}

			if (!acquired)
			{
				locks.Dispose();
				guard = null;
				return false;
			}

			guard = new PhaseExecutionGuard(locks, lockId, owner, lease - (releaseMargin ?? ReleaseMargin), held, log);
			return true;
		}

		/// <summary>
		/// Releases ownership. Can be called from any thread, and never throws: an exception would hide the one of the phases.
		/// </summary>
		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;

			try
			{
				if (_held.Elapsed < _releasableFor)
				{
					_locks.Unlock(_lockId, _owner);
				}
				else
				{
					// The lock is not tied to its owner on the Lock Manager, so releasing it now could release the lock of the next execution.
					Log($"The orchestration lock ({_lockId}) was not released: its lease ended, so another execution may own it by now.");
				}
			}
			catch (Exception e)
			{
				// The lease releases the lock.
				Log($"Unable to release the orchestration lock ({_lockId}): {e}");
			}

			try
			{
				_locks.Dispose();
			}
			catch (Exception e)
			{
				Log($"Unable to close the connection with the Lock Manager: {e}");
			}
		}

		internal static string GetName(Guid jobInfoId, Guid eventId, string nodeId)
		{
			// Node IDs are free text, so they are hashed to keep the lock ID short.
			using (var sha = SHA256.Create())
			{
				byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(nodeId));
				string nodeHash = String.Concat(hash.Take(16).Select(b => b.ToString("x2")));

				return $"MediaOpsLive.OrchestrationPhases.{jobInfoId:N}.{eventId:N}.{nodeHash}";
			}
		}

		private void Log(string message)
		{
			try
			{
				_log?.Invoke(message);
			}
			catch (Exception)
			{
				// Logging is best effort.
			}
		}

		internal interface IPhaseLocks : IDisposable
		{
			/// <param name="lockId">The ID of the lock.</param>
			/// <param name="owner">Identifies the execution that takes the lock.</param>
			/// <param name="lease">The time after which the lock is released automatically.</param>
			/// <returns><see langword="false"/> when the lock is held by another owner.</returns>
			bool TryLock(string lockId, string owner, TimeSpan lease);

			void Unlock(string lockId, string owner);
		}

		/// <summary>
		/// Cluster-wide locks, taken on the <see cref="LockManagerElementName"/> element.
		/// </summary>
		private sealed class LockManagerPhaseLocks : IPhaseLocks
		{
			private static readonly string Unreachable = $"Unable to reach the Lock Manager element '{LockManagerElementName}', which is needed to coordinate orchestration";

			private readonly SkylineLockManagerConnectorApi _api;
			private readonly TimeSpan? _wait;

			public LockManagerPhaseLocks(IConnection connection, TimeSpan? wait = null)
			{
				_wait = wait;
				if (connection == null)
				{
					throw new InvalidOperationException($"{Unreachable}: the script has no connection with DataMiner.");
				}

				try
				{
					_api = new SkylineLockManagerConnectorApi(connection, LockManagerElementName, NullLoggerFactory.Instance);
				}
				catch (Exception e)
				{
					throw new InvalidOperationException($"{Unreachable}: {e.Message}", e);
				}
			}

			public bool TryLock(string lockId, string owner, TimeSpan lease)
			{
				ILockObjectsResult result;

				try
				{
					result = _api.LockObject(new LockObjectRequest
					{
						ObjectId = lockId,
						ObjectDescription = "MediaOps Live orchestration",
						ContextInfo = owner,
						AutoUnlockTimeSpan = lease,
					}, _wait);
				}
				catch (Exception e)
				{
					throw new InvalidOperationException($"{Unreachable}: {e.Message}", e);
				}

				// A lock that is refused is still answered; no answer must not be mistaken for a node that another execution owns.
				if (result?.LockInfosPerObjectId == null || !result.LockInfosPerObjectId.TryGetValue(lockId, out ILockInfo lockInfo))
				{
					throw new InvalidOperationException($"{Unreachable}: it did not answer the lock request.");
				}

				return lockInfo.IsGranted;
			}

			public void Unlock(string lockId, string owner)
			{
				// The Lock Manager releases by object ID only. The guard's margin reduces the risk, but a delayed request can still release a later owner's lock.
				_api.UnlockObject(new UnlockObjectRequest { ObjectId = lockId });
			}

			public void Dispose()
			{
				_api.Dispose();
			}
		}

		/// <summary>
		/// Process-wide locks with the same lease semantics as the Lock Manager.
		/// </summary>
		internal sealed class InMemoryPhaseLocks : IPhaseLocks
		{
			private readonly Dictionary<string, KeyValuePair<string, DateTime>> _ownerAndExpiryPerLockId = new Dictionary<string, KeyValuePair<string, DateTime>>();

			public bool TryLock(string lockId, string owner, TimeSpan lease)
			{
				lock (_ownerAndExpiryPerLockId)
				{
					DateTime now = DateTime.UtcNow;
					if (_ownerAndExpiryPerLockId.TryGetValue(lockId, out KeyValuePair<string, DateTime> held) && held.Value > now)
					{
						return false;
					}

					_ownerAndExpiryPerLockId[lockId] = new KeyValuePair<string, DateTime>(owner, now + lease);
					return true;
				}
			}

			public void Unlock(string lockId, string owner)
			{
				lock (_ownerAndExpiryPerLockId)
				{
					if (_ownerAndExpiryPerLockId.TryGetValue(lockId, out KeyValuePair<string, DateTime> held) && held.Key == owner)
					{
						_ownerAndExpiryPerLockId.Remove(lockId);
					}
				}
			}

			public void Dispose()
			{
				// Shared by every execution in the process, so nothing to dispose.
			}
		}
	}
}
