using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Campaigns;
using AccessReview.Core.GitHub;
using AccessReview.Core.People;
using AccessReview.Core.Systems;

namespace AccessReview.Tests.Campaigns;

public sealed class RiskHintsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 8);
    private static readonly Guid BillingAdmin = Guid.CreateVersion7();

    private static readonly HintPerson Engineer = new(PersonStatus.Active, null, "Engineering");

    private static HintGrant Grant(
        HintPerson? person, bool privileged = false, DateTimeOffset? lastLogin = null,
        string kind = ConnectedSystem.Csv, string key = "billing:admin") =>
        new(kind, BillingAdmin, key, privileged, lastLogin, person);

    private static RiskHints Rules(int departmentSize = 0, int holders = 0) => new(
        new Dictionary<string, int> { ["Engineering"] = departmentSize },
        new Dictionary<(string, Guid), int> { [("Engineering", BillingAdmin)] = holders },
        Now,
        Today);

    private static string Names(params string[] hints) => string.Join(' ', hints);

    private static string Names(ItemHints hints) => string.Join(' ', hints.Hints);

    private static string Detail(ItemHints hints, string hint) => JsonSerializer.Serialize(hints.Details[hint]);

    [Fact]
    public void AnOrdinaryGrantHasNoHints()
    {
        var hints = Rules(departmentSize: 10, holders: 5).For(Grant(Engineer, lastLogin: Now.AddDays(-3)));

        Assert.Empty(hints.Hints);
        Assert.Empty(hints.Details);
    }

    [Fact]
    public void AnAccountWithNoPersonIsUnlinked()
    {
        Assert.Equal(Names(Hint.Unlinked), Names(Rules().For(Grant(person: null))));
    }

    [Fact]
    public void SomeoneMarkedLeftIsALeaver()
    {
        var left = new HintPerson(PersonStatus.Left, Today.AddDays(-30), "Engineering");

        var hints = Rules().For(Grant(left));

        Assert.Equal(Names(Hint.Leaver), Names(hints));
        Assert.Equal("""{"status":"left","endedOn":"2026-11-08"}""", Detail(hints, Hint.Leaver));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(14, false)]
    public void AnEndDateCountsOnceItHasPassed(int days, bool leaver)
    {
        var leaving = new HintPerson(PersonStatus.Active, Today.AddDays(days), null);

        Assert.Equal(leaver, Rules().For(Grant(leaving)).Hints.Contains(Hint.Leaver));
    }

    [Theory]
    [InlineData(91, true)]
    [InlineData(90, false)]
    [InlineData(1, false)]
    public void DormantMeansNoLoginForMoreThan90Days(int days, bool dormant)
    {
        var hints = Rules().For(Grant(Engineer, lastLogin: Now.AddDays(-days)));

        Assert.Equal(dormant, hints.Hints.Contains(Hint.Dormant));
    }

    [Fact]
    public void ASystemWithoutLoginTimesIsNeverDormant()
    {
        Assert.DoesNotContain(Hint.Dormant, Rules().For(Grant(Engineer, lastLogin: null)).Hints);
    }

    [Fact]
    public void DormantSaysWhenTheLastLoginWas()
    {
        var hints = Rules().For(Grant(Engineer, lastLogin: Now.AddDays(-120)));

        Assert.Equal("""{"lastLoginAt":"2026-08-10T12:00:00+00:00","days":120}""", Detail(hints, Hint.Dormant));
    }

    [Fact]
    public void APrivilegedEntitlementIsFlagged()
    {
        Assert.Equal(Names(Hint.Privileged), Names(Rules().For(Grant(Engineer, privileged: true))));
    }

    [Fact]
    public void OutsideCollaboratorOnlyMeansSomethingOnGitHub()
    {
        var github = Rules().For(Grant(Engineer, kind: ConnectedSystem.GitHub, key: GitHubGrants.OutsideCollaborator));
        var csv = Rules().For(Grant(Engineer, kind: ConnectedSystem.Csv, key: GitHubGrants.OutsideCollaborator));

        Assert.Equal(Names(Hint.OutsideCollaborator), Names(github));
        Assert.Empty(csv.Hints);
    }

    [Fact]
    public void RareForTeamShowsTheCount()
    {
        var hints = Rules(departmentSize: 14, holders: 2).For(Grant(Engineer));

        Assert.Equal(Names(Hint.RareForTeam), Names(hints));
        Assert.Equal("""{"department":"Engineering","holders":2,"size":14}""", Detail(hints, Hint.RareForTeam));
    }

    [Theory]
    [InlineData(5, 1, false)] // exactly 20%
    [InlineData(6, 1, true)]
    [InlineData(10, 2, false)] // exactly 20%
    [InlineData(11, 2, true)]
    [InlineData(4, 1, false)] // department too small to say
    [InlineData(4, 0, false)]
    public void RareForTeamEdges(int size, int holders, bool rare)
    {
        var hints = Rules(departmentSize: size, holders: holders).For(Grant(Engineer));

        Assert.Equal(rare, hints.Hints.Contains(Hint.RareForTeam));
    }

    [Fact]
    public void RareForTeamNeedsADepartmentAndAnActivePerson()
    {
        var rules = Rules(departmentSize: 20, holders: 1);
        var noDepartment = new HintPerson(PersonStatus.Active, null, null);
        var otherDepartment = new HintPerson(PersonStatus.Active, null, "Sales");
        var left = new HintPerson(PersonStatus.Left, Today.AddDays(-1), "Engineering");

        Assert.Empty(rules.For(Grant(noDepartment)).Hints);
        Assert.Empty(rules.For(Grant(otherDepartment)).Hints);
        Assert.Equal(Names(Hint.Leaver), Names(rules.For(Grant(left))));
    }

    [Fact]
    public void HintsAddUpInAFixedOrder()
    {
        var left = new HintPerson(PersonStatus.Left, Today.AddDays(-200), "Engineering");

        var hints = Rules().For(Grant(left, privileged: true, lastLogin: Now.AddDays(-200), kind: ConnectedSystem.GitHub, key: GitHubGrants.OutsideCollaborator));

        Assert.Equal(Names(Hint.Leaver, Hint.Dormant, Hint.Privileged, Hint.OutsideCollaborator), Names(hints));
    }
}
