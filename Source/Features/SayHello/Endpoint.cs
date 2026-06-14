namespace SayHello;

sealed class Endpoint(TimeProvider timeProvider) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/hello");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request r, CancellationToken c)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var age = today.Year - r.BirthDate.Year;

        if (r.BirthDate > today.AddYears(-age))
            age--;

        await Send.OkAsync(new()
        {
            Message = $"Hello {r.FirstName} {r.LastName}. You are {age} years old."
        });
    }
}