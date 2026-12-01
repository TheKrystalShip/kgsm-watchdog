using Microsoft.Extensions.Logging.Abstractions;
using TheKrystalShip.KGSM.Core.Models;
using TheKrystalShip.KGSM.Engine.Contracts.Blueprints;
using TheKrystalShip.KGSM.Firewall.Contracts;
using TheKrystalShip.KGSM.Watchdog.Firewall;
using TheKrystalShip.KGSM.Watchdog.Model;

namespace TheKrystalShip.KGSM.Watchdog.Tests;

/// <summary>
/// Covers the host-firewall side effect the supervisor hangs off a bring-up and a deliberate stop: the
/// per-instance gate, the no-ports skip, and the mapping from the authority's reply onto the three-token
/// outcome the supervisor logs and reasons about.
/// <para>
/// The distinction under test throughout is <b>Applied vs. everything else</b>, because it is what
/// separates "the ports are measurably open" from a staged-but-unenforced rule, a backend that cannot do
/// it, and an authority that could not be reached.
/// </para>
/// <para>
/// Nothing here records an event. kgsm-firewall performs the change and writes
/// <c>instance_ports_opened</c> to its own journal; this daemon asks, and asking is not doing.
/// </para>
/// </summary>
public sealed class FirewallPortsServiceTests
{
    private static InstanceSpec Native(bool firewallManaged, params PortMapping[] ports) => new()
    {
        Name = "fw-test",
        Runtime = BlueprintRuntime.Native,
        EnableFirewallManagement = firewallManaged,
        Ports = [.. ports],
    };

    private static PortMapping Port(int port, string proto = "tcp")
        => new() { Start = port, End = port, Protocol = proto };

    private static FirewallPortsService NewService(FakeFirewall fake)
        => new(fake, NullLogger<FirewallPortsService>.Instance);

    // ---- the per-instance gate ---------------------------------------------------------------

    [Fact]
    public async Task Open_is_skipped_and_never_reaches_the_authority_when_management_is_off()
    {
        // `files firewall disable` is an explicit "stop managing this instance". A bring-up must not
        // quietly undo it, so the authority is not even asked.
        var fake = new FakeFirewall();
        var outcome = await NewService(fake).OpenAsync(Native(firewallManaged: false, Port(25565)));

        Assert.Equal(FirewallPortsOutcome.Skipped, outcome);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Close_is_skipped_and_never_reaches_the_authority_when_management_is_off()
    {
        var fake = new FakeFirewall();
        var outcome = await NewService(fake).CloseAsync(Native(firewallManaged: false, Port(25565)));

        Assert.Equal(FirewallPortsOutcome.Skipped, outcome);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Open_with_no_declared_ports_skips_rather_than_owning_an_empty_rule_set()
    {
        var fake = new FakeFirewall();
        var outcome = await NewService(fake).OpenAsync(Native(firewallManaged: true));

        Assert.Equal(FirewallPortsOutcome.Skipped, outcome);
        Assert.Empty(fake.Calls);
    }

    // ---- the happy paths ---------------------------------------------------------------------

    [Fact]
    public async Task Open_hands_the_instances_ports_to_the_authority_verbatim()
    {
        var fake = new FakeFirewall { Next = new FirewallActionResult { Ok = true, Outcome = FirewallOutcome.Applied } };

        var outcome = await NewService(fake).OpenAsync(
            Native(firewallManaged: true, Port(25565, "tcp"), Port(25565, "udp")));

        Assert.Equal(FirewallPortsOutcome.Applied, outcome);
        var call = Assert.Single(fake.Calls);
        Assert.Equal("ensure-open", call.Verb);
        Assert.Equal("fw-test", call.Instance);
        Assert.Equal(["25565/tcp", "25565/udp"], call.Ports);
    }

    [Fact]
    public async Task Close_removes_by_ownership_tag_even_for_an_instance_with_no_ports()
    {
        // Removal is addressed by name, so it still cleans up an instance whose declared ports were
        // emptied after the rule was written.
        var fake = new FakeFirewall { Next = new FirewallActionResult { Ok = true, Outcome = FirewallOutcome.Removed } };

        var outcome = await NewService(fake).CloseAsync(Native(firewallManaged: true));

        Assert.Equal(FirewallPortsOutcome.Applied, outcome);
        var call = Assert.Single(fake.Calls);
        Assert.Equal("remove", call.Verb);
        Assert.Equal("fw-test", call.Instance);
    }

    // ---- everything that must NOT produce an event -------------------------------------------

    [Fact]
    public async Task A_staged_rule_on_an_inactive_backend_is_not_an_opened_event()
    {
        // ufw is installed but disabled: the rule persists and takes effect on the next `ufw enable`.
        // The port is reachable meanwhile because nothing filters — but no enforced open happened, and
        // claiming one would describe a state the authority never entered.
        var fake = new FakeFirewall
        {
            Next = new FirewallActionResult { Ok = true, Outcome = FirewallOutcome.AppliedInactive, Backend = "ufw" },
        };

        var outcome = await NewService(fake).OpenAsync(Native(firewallManaged: true, Port(25565)));

        Assert.Equal(FirewallPortsOutcome.Skipped, outcome);
    }

    [Fact]
    public async Task A_noop_is_not_an_opened_event()
    {
        var fake = new FakeFirewall { Next = new FirewallActionResult { Ok = true, Outcome = FirewallOutcome.NoOp } };

        Assert.Equal(FirewallPortsOutcome.Skipped,
            await NewService(fake).OpenAsync(Native(firewallManaged: true, Port(25565))));
    }

    [Fact]
    public async Task A_backend_that_cannot_do_it_is_skipped_not_failed()
    {
        // A host with no firewall at all. Nothing is wrong, and warning on every start would be noise.
        var fake = new FakeFirewall
        {
            Next = new FirewallActionResult { Ok = false, Outcome = FirewallOutcome.Unsupported, Backend = "none" },
        };

        Assert.Equal(FirewallPortsOutcome.Skipped,
            await NewService(fake).OpenAsync(Native(firewallManaged: true, Port(25565))));
    }

    [Fact]
    public async Task A_rejected_rule_is_failed()
    {
        var fake = new FakeFirewall
        {
            Next = new FirewallActionResult { Ok = false, Outcome = FirewallOutcome.Failed, Backend = "ufw", Detail = "rejected" },
        };

        Assert.Equal(FirewallPortsOutcome.Failed,
            await NewService(fake).OpenAsync(Native(firewallManaged: true, Port(25565))));
    }

    [Fact]
    public async Task An_unreachable_authority_is_failed_and_never_escapes_as_an_exception()
    {
        // The client signals unreachable by throwing. If that escaped, it would fault the supervisor's
        // fire-and-forget task instead of being reported as "the ports were not opened".
        var fake = new FakeFirewall { Throw = new FirewallException("no socket") };

        Assert.Equal(FirewallPortsOutcome.Failed,
            await NewService(fake).OpenAsync(Native(firewallManaged: true, Port(25565))));
        Assert.Equal(FirewallPortsOutcome.Failed,
            await NewService(fake).CloseAsync(Native(firewallManaged: true, Port(25565))));
    }

    /// <summary>
    /// An <see cref="IFirewallService"/> that records what it was asked for and answers with a canned
    /// result (or throws the unreachable signal). Read-only members the service never calls throw.
    /// </summary>
    internal sealed class FakeFirewall : IFirewallService
    {
        internal sealed record Call(
            string Verb, string Instance, string[] Ports, string? Actor, string? Origin,
            string? Conversation = null, bool? Attended = null);

        public List<Call> Calls { get; } = [];
        public FirewallActionResult Next { get; set; } = new() { Ok = true, Outcome = FirewallOutcome.Applied };
        public FirewallException? Throw { get; set; }

        public Task<FirewallActionResult> EnsureOpenAsync(
            string instanceName, IReadOnlyList<PortDto> ports, string? actor = null,
            string? origin = null, string? conversation = null, bool? attended = null,
            CancellationToken cancellationToken = default)
        {
            if (Throw is not null) throw Throw;
            Calls.Add(new Call("ensure-open", instanceName,
                [.. ports.Select(p => p.Start == p.End ? $"{p.Start}/{p.Protocol}" : $"{p.Start}:{p.End}/{p.Protocol}")],
                actor, origin, conversation, attended));
            return Task.FromResult(Next);
        }

        public Task<FirewallActionResult> RemoveAsync(
            string instanceName, string? actor = null, string? origin = null,
            string? conversation = null, bool? attended = null, CancellationToken cancellationToken = default)
        {
            if (Throw is not null) throw Throw;
            Calls.Add(new Call("remove", instanceName, [], actor, origin, conversation, attended));
            return Task.FromResult(Next);
        }

        public Task<FirewallListResult> ListOwnedAsync(string? instanceName = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<FirewallBackendInfo> BackendAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public void Dispose() { }
    }
}
