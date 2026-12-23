namespace Kaimo_File_Server.Core.Logging;

/// <summary>What part of the server a log line is about (see <see cref="LogClassifier"/>).</summary>
public enum LogArea
{
    Files,
    /// <summary>ACLs, departments, per-user service access and share links.</summary>
    Permissions,
    /// <summary>Users, sign-in, tokens and login protection.</summary>
    Accounts,
    /// <summary>Syncs, external storage connections, virtual shares and client devices.</summary>
    Sync,
    Backup,
    Search,
    /// <summary>The SMB service of this server: Samba, its bridge and its settings.</summary>
    Smb,
    /// <summary>Everything else, including all framework lines.</summary>
    System
}
