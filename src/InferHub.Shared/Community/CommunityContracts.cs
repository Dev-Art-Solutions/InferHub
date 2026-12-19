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
/// <param name="UncheckedMicroPoints">Phase 178: earned and waiting for a check; a failed one takes it. 0 from a hub before 3.139.</param>
/// <param name="BenchedUntil">Phase 178: the account failed a check and is sent no work until then.</param>
/// <param name="BenchedFor">Phase 178: which check — a model and a kind, never a request.</param>
public sealed record CommunityStanding(
    string? Account, bool Earning, long MicroPoints, long PendingMicroPoints,
    long UncheckedMicroPoints = 0, DateTimeOffset? BenchedUntil = null, string? BenchedFor = null);
