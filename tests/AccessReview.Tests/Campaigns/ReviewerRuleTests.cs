using AccessReview.Core.Campaigns;
using AccessReview.Core.People;

namespace AccessReview.Tests.Campaigns;

public sealed class ReviewerRuleTests
{
    private readonly Guid _adminUser = Guid.CreateVersion7();
    private readonly Guid _secondAdminUser = Guid.CreateVersion7();
    private readonly Guid _ownerUser = Guid.CreateVersion7();
    private readonly Guid _managerUser = Guid.CreateVersion7();
    private readonly Guid _employeeUser = Guid.CreateVersion7();
    private readonly Dictionary<Guid, ReviewerPerson> _people = [];
    private readonly HashSet<Guid> _enabled = [];

    public ReviewerRuleTests()
    {
        _enabled.UnionWith([_adminUser, _secondAdminUser, _ownerUser, _managerUser, _employeeUser]);
    }

    private ReviewerPerson Add(Guid? userId = null, Guid? managerId = null, string status = PersonStatus.Active)
    {
        var person = new ReviewerPerson(Guid.CreateVersion7(), userId, managerId, status);
        _people[person.Id] = person;
        return person;
    }

    private ReviewerRule Rule() => new(_people, _enabled, [_adminUser, _secondAdminUser]);

    [Fact]
    public void TheManagerReviewsFirst()
    {
        var manager = Add(_managerUser);
        var employee = Add(managerId: manager.Id);

        Assert.Equal(_managerUser, Rule().For(employee.Id, _ownerUser));
    }

    [Fact]
    public void AManagerWithoutALoginFallsToTheSystemOwner()
    {
        var manager = Add(userId: null);
        var employee = Add(managerId: manager.Id);

        Assert.Equal(_ownerUser, Rule().For(employee.Id, _ownerUser));
    }

    [Fact]
    public void AManagerWhoLeftOrIsDisabledIsSkipped()
    {
        var left = Add(_managerUser, status: PersonStatus.Left);
        var employee = Add(managerId: left.Id);
        Assert.Equal(_ownerUser, Rule().For(employee.Id, _ownerUser));

        var disabled = Add(_secondAdminUser);
        var other = Add(managerId: disabled.Id);
        _enabled.Remove(_secondAdminUser);
        Assert.Equal(_ownerUser, Rule().For(other.Id, _ownerUser));
    }

    [Fact]
    public void AnUnlinkedAccountGoesToTheOwnerThenAnAdmin()
    {
        Assert.Equal(_ownerUser, Rule().For(personId: null, _ownerUser));
        Assert.Equal(_adminUser, Rule().For(personId: null, systemOwnerUserId: null));
    }

    [Fact]
    public void TheOwnersOwnAccessGoesToAnAdmin()
    {
        var owner = Add(_ownerUser);

        Assert.Equal(_adminUser, Rule().For(owner.Id, _ownerUser));
    }

    [Fact]
    public void AnAdminsOwnAccessGoesToAnotherAdmin()
    {
        var admin = Add(_adminUser);

        Assert.Equal(_secondAdminUser, Rule().For(admin.Id, systemOwnerUserId: null));
    }

    [Fact]
    public void ADisabledOwnerIsSkipped()
    {
        _enabled.Remove(_ownerUser);

        Assert.Equal(_adminUser, Rule().For(personId: null, _ownerUser));
    }

    [Fact]
    public void NobodyQualifiesInATwoPersonCompany()
    {
        // The only Admin is also the only manager, and this is their own access.
        var admin = Add(_adminUser);
        var rule = new ReviewerRule(_people, _enabled, [_adminUser]);

        Assert.Null(rule.For(admin.Id, systemOwnerUserId: _adminUser));
    }

    [Fact]
    public void APersonMissingFromTheHrDataIsTreatedAsUnlinked()
    {
        Assert.Equal(_ownerUser, Rule().For(Guid.CreateVersion7(), _ownerUser));
    }

    [Fact]
    public void AllowedChecksTheLoginAndTheSelfRule()
    {
        var rule = Rule();

        Assert.True(rule.Allowed(_managerUser, _employeeUser));
        Assert.True(rule.Allowed(_managerUser, personUserId: null));
        Assert.False(rule.Allowed(_employeeUser, _employeeUser));
        Assert.False(rule.Allowed(Guid.CreateVersion7(), _employeeUser));
    }
}
