using SayHello;

namespace Tests.SayHello;

public class Tests(App App) : TestBase<App>
{
    [Fact, Priority(1)]
    public async Task Invalid_User_Input()
    {
        var (rsp, res) = await App.Client.POSTAsync<Endpoint, Request, ProblemDetails>(
                             new()
                             {
                                 FirstName = "x",
                                 LastName = "y"
                             });

        rsp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        res.Errors.Count().ShouldBe(2);
        res.Errors.Select(e => e.Name).ShouldBe(["firstName", "lastName"]);
    }

    [Fact, Priority(2)]
    public async Task Valid_User_Input()
    {
        var (rsp, res) = await App.Client.POSTAsync<Endpoint, Request, Response>(
                             new()
                             {
                                 FirstName = "Mike",
                                 LastName = "Kelso",
                                 BirthDate = new(2006, 06, 03)
                             });

        rsp.StatusCode.ShouldBe(HttpStatusCode.OK);
        res.Message.ShouldBe("Hello Mike Kelso. You are 20 years old.");
    }

    [Fact, Priority(3)]
    public async Task Valid_User_Input_With_Different_Age()
    {
        var (rsp, res) = await App.Client.POSTAsync<Endpoint, Request, Response>(
                             new()
                             {
                                 FirstName = "Jackie",
                                 LastName = "Burkhart",
                                 BirthDate = new(2000, 12, 31)
                             });

        rsp.StatusCode.ShouldBe(HttpStatusCode.OK);
        res.Message.ShouldBe("Hello Jackie Burkhart. You are 25 years old.");
    }
}