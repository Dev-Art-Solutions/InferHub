namespace InferHub.Shared.Community;

/// <summary>
/// Phase 175. On a registration: this node works for the community. Present at all means the hub sends it only requests whose
/// sender accepted that, and none of the operator's data.
/// </summary>
/// <param name="Account">Whose the points are (<see cref="AccountId"/>). Null: it works and earns nothing.</param>
/// <param name="Guest">
/// Phase 176: it came with the community's secret and not the fleet's. Written by the coordinator over whatever the node says.
/// </param>
public sealed record NodeCommunity(string? Account, bool Guest = false);

/// <summary>What a community node is told about its own account when it asks.</summary>
/// <param name="Earning">Whether this coordinator keeps points at all (<c>Community:Enabled</c>).</param>
/// <param name="PendingMicroPoints">Earned and not yet written to the book.</param>
public sealed record CommunityStanding(string? Account, bool Earning, long MicroPoints, long PendingMicroPoints);
