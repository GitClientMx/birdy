using System.Text.Json.Nodes;
using birdy.Core;

namespace birdy.Tests;

public class LiveServerTests
{
    [Fact]
    public void KeepsTheLoginInTheEnvironmentAndTheServerOnThisComputer()
    {
        var options = new CameraOptions { Host = "camera.local", UserName = "test user", Password = "p@ss:w/rd" };

        var info = LiveServer.CreateStartInfo("go2rtc.exe", "config.yaml", options);
        var config = JsonNode.Parse(LiveServer.CreateConfig(options, 1234))!;

        Assert.Equal(["-config", "config.yaml"], info.ArgumentList);
        Assert.Equal(("test%20user", "p%40ss%3Aw%2Frd"), (info.Environment["CAM_USER"], info.Environment["CAM_PASS"]));
        Assert.Equal("127.0.0.1:1234", (string?)config["rtsp"]!["listen"]);
        Assert.Equal("", (string?)config["api"]!["listen"]);
        Assert.Equal("", (string?)config["webrtc"]!["listen"]);
        Assert.Equal(
            "dvrip://${CAM_USER}:${CAM_PASS}@camera.local:34567?channel=0&subtype=0",
            (string?)config["streams"]!["camera"]);
    }
}
