namespace AccessReview.Core.People;

/// <summary>Someone from the HR export (S3). Not a login: a person may never sign in.</summary>
public sealed class Person
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string EmployeeId { get; init; }
    public required string Email { get; set; }
    public required string DisplayName { get; set; }
    public string? Department { get; set; }
    public Guid? ManagerId { get; set; }
    public string Status { get; set; } = PersonStatus.Active;
    public DateOnly? EndedOn { get; set; }
    public Guid? UserId { get; set; }
}

public static class PersonStatus
{
    public const string Active = "active";
    public const string Left = "left";
}
