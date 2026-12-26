using AccessReview.Core.Systems;

namespace AccessReview.Tests.Systems;

public sealed class PersonSuggesterTests
{
    private static PersonCandidate Person(string id, string email, string name) =>
        new(Guid.CreateVersion7(), id, email, name, "active");

    private static readonly PersonCandidate[] People =
    [
        Person("E1", "sam.lee@acme.test", "Sam Lee"),
        Person("E2", "priya.k@acme.test", "Priya Anand Kumar"),
        Person("E3", "alex1@acme.test", "Alex Stone"),
        Person("E4", "alex2@acme.test", "Alex Stone"),
        Person("E5", "jo@acme.test", "Jo Li"),
        Person("E6", "zoë.müller@acme.test", "Zoë Müller"),
        Person("E7", "cher@acme.test", "Cher"),
    ];

    [Theory]
    [InlineData("sam-lee", "E1")]
    [InlineData("SamLee", "E1")]
    [InlineData("lee_sam", "E1")]
    [InlineData("samlee92", "E1")]
    [InlineData("slee", "E1")]
    [InlineData("saml", "E1")]
    [InlineData("sam.lee+aws@other.test", "E1")]
    [InlineData("priyak", "E2")]
    [InlineData("priya-kumar", "E2")]
    [InlineData("priyaanandkumar", "E2")]
    [InlineData("pkumar", "E2")]
    [InlineData("alex2", "E4")]
    [InlineData("zoë-müller", "E6")]
    [InlineData("cher", "E7")]
    public void ALoginThatFitsOnePersonSuggestsThem(string login, string employeeId) =>
        Assert.Equal(employeeId, new PersonSuggester(People).For(login)?.EmployeeId);

    [Theory]
    [InlineData("alexstone")] // Two people with that name: either would be a guess.
    [InlineData("astone")]
    [InlineData("jo")] // Too short to mean anything.
    [InlineData("jli")]
    [InlineData("deploy-bot")]
    [InlineData("sam")]
    [InlineData("samleeson")]
    [InlineData("12345")]
    [InlineData("---")]
    [InlineData("")]
    public void AnythingElseSuggestsNobody(string login) => Assert.Null(new PersonSuggester(People).For(login));

    [Fact]
    public void AFullMatchBeatsAnInitialOne()
    {
        var people = new[] { Person("E1", "x1@acme.test", "Sam Lee"), Person("E2", "slee@acme.test", "Stella Leeds") };

        Assert.Equal("E2", new PersonSuggester(people).For("slee")?.EmployeeId);
    }

    [Fact]
    public void NobodyInTheHrDataSuggestsNobody() => Assert.Null(new PersonSuggester([]).For("samlee"));
}
