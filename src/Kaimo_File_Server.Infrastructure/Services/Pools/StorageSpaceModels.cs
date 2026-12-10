using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Infrastructure.Services.Pools;

/// <summary>A volume the <see cref="StorageSpaceMonitor"/> watches: a pool or the system data.</summary>
public sealed record StorageVolume(string Name, string Path, bool IsSystemData);

/// <summary>The last probe of one watched volume.</summary>
public sealed record StorageVolumeState(StorageVolume Volume, DiskSpaceStatus Status);
