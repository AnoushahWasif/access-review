using AccessReview.Core.Imports;
using Microsoft.AspNetCore.Http.Features;

namespace AccessReview.Web.Imports;

internal sealed record UploadedFile(byte[] Content, string FileName, bool Confirm);

/// <summary>Reads a multipart upload with the 5 MB limit of SR8, checked before and while reading.</summary>
internal static class UploadForm
{
    public const string FileField = "file";
    public const string ConfirmField = "confirm";

    // Room for the multipart boundaries and the confirm field around a file at the limit.
    private const long Overhead = 64 * 1024;

    public static async Task<(UploadedFile? File, IResult? Error)> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return (null, Invalid("Send the file as multipart/form-data, in a field called 'file'."));
        }
        // Refuse a declared-too-big body before reading any of it.
        if (request.ContentLength > Upload.MaxBytes + Overhead)
        {
            return (null, TooLarge());
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(
                new FormOptions { MultipartBodyLengthLimit = Upload.MaxBytes + Overhead, ValueCountLimit = 10 },
                cancellationToken);
        }
        catch (InvalidDataException)
        {
            // A body with no length header (chunked) that turns out too big, or a broken multipart body.
            return (null, TooLarge());
        }

        var file = form.Files[FileField];
        if (file is null || file.Length == 0)
        {
            return (null, Invalid("The 'file' field is missing or empty."));
        }
        if (file.Length > Upload.MaxBytes)
        {
            return (null, TooLarge());
        }

        var content = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(content, cancellationToken);
        }
        var confirm = string.Equals(form[ConfirmField], "true", StringComparison.OrdinalIgnoreCase);
        return (new UploadedFile(content, SafeName(file.FileName), confirm), null);
    }

    /// <summary>The client's file name is only a label: no path, no control characters, at most 256 characters.</summary>
    internal static string SafeName(string? name)
    {
        var bare = Path.GetFileName((name ?? "").Replace('\\', '/'));
        var clean = new string(bare.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? "upload.csv" : clean[..Math.Min(clean.Length, 256)];
    }

    private static IResult Invalid(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [FileField] = [message] });

    private static IResult TooLarge() => Results.Problem(
        statusCode: StatusCodes.Status413PayloadTooLarge,
        title: "File too large",
        detail: "Uploads can be at most 5 MB. Split the file.");
}
