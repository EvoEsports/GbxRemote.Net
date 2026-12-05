using System.Linq;
using System.Threading.Tasks;

namespace GbxRemote.Net.Tests.Fakes;

/// <summary>
///     Answers the mode script method <c>Probe.GetScore</c> and sends a chat message after it.
/// </summary>
public static class ModeScriptServer
{
    public sealed class Score
    {
        public string Login { get; set; }

        public int Points { get; set; }
    }

    public static async Task<string> Respond(FakeRequest request)
    {
        if (request is { Method: "TriggerModeScriptEventArray" } && request.Params[0].Value == "Probe.GetScore")
        {
            var responseId = request.Params[1].Descendants("string").Last().Value;
            _ = Task.Run(async () =>
            {
                await request.Server.SendCallbackAsync("ManiaPlanet.ModeScriptCallbackArray",
                    Xml.String("Probe.Score"),
                    Xml.Array(Xml.String($$"""{"responseid":"{{responseId}}","Login":"probe","Points":42}""")));
                await request.Server.SendCallbackAsync("ManiaPlanet.PlayerChat",
                    Xml.Int(1), Xml.String("probe"), Xml.String("hello"), Xml.Bool(false), Xml.Int(0));
            });
        }

        return Xml.Bool(true);
    }
}
