using System.Text.Json.Nodes;

var root = Environment.GetEnvironmentVariable("CRASH_PAYLOAD_ROOT")
    ?? throw new InvalidOperationException("CRASH_PAYLOAD_ROOT is required.");
var releaseId = Environment.GetEnvironmentVariable("CRASH_RELEASE_ID")
    ?? throw new InvalidOperationException("CRASH_RELEASE_ID is required.");
var bundlePath = Path.Combine(root, "bundle.json");
var document = JsonNode.Parse(File.ReadAllText(bundlePath))!.AsObject();
document["releaseId"] = releaseId;
File.WriteAllText(bundlePath, document.ToJsonString());
return 1;
