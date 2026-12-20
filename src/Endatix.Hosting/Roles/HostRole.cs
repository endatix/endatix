namespace Endatix.Hosting.Roles;

/// <summary>The role hosts that decide for themselves whether they run jobs and relay the outbox.</summary>
internal enum HostRole
{
    Jobs,
    Api,
}
