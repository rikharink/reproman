using Wolverine;
using Wolverine.Http;

namespace Application;

public sealed record ReproRequest(string Name);

public static class ReproEndpoint
{
    [WolverinePost("api/v1/repro")]
    public static OutgoingMessages Handle(ReproRequest request)
    {
        var outgoingMessages = new OutgoingMessages();
        outgoingMessages.Delay(new ReproduceBug(request.Name), TimeSpan.FromSeconds(30));
        return outgoingMessages;   
    }
}

public sealed record ReproduceBug(string Name);

public static class ReproduceBugHandler
{
    public static void Handle(ReproduceBug command)
    {
        Console.WriteLine($"Reproducing bug for {command.Name}");
    }
}

