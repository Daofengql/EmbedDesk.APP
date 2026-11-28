using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using EmbedDesk.Harness;

namespace EmbedDesk.App.SmokeTests;

internal static class McpHarnessChecks
{
    internal static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-McpHarness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CheckCodex(directory);
            CheckClaude(directory);
            CheckDsh(directory);
            CheckOpenCode(directory);
            CheckOmp(directory);
            CheckDiscovery(directory);
            Console.WriteLine("PASS Codex, Claude Code, DSH, OpenCode and OMP MCP configuration installers preserve unrelated settings");
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void CheckDiscovery(string root)
    {
        var oldXdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var oldPi = Environment.GetEnvironmentVariable("PI_CONFIG_DIR");
        var oldProfile = Environment.GetEnvironmentVariable("OMP_PROFILE");
        var oldPiProfile = Environment.GetEnvironmentVariable("PI_PROFILE");
        try
        {
            var configRoot = Path.Combine(root, "discovery-config");
            var piRoot = Path.Combine(root, "discovery-pi");
            var openCode = Path.Combine(configRoot, "opencode", "opencode.json");
            var omp = Path.Combine(piRoot, "agent", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(openCode)!);
            Directory.CreateDirectory(Path.GetDirectoryName(omp)!);
            File.WriteAllText(openCode, "{}");
            File.WriteAllText(omp, "{}");
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", configRoot);
            Environment.SetEnvironmentVariable("PI_CONFIG_DIR", piRoot);
            Environment.SetEnvironmentVariable("OMP_PROFILE", null);
            Environment.SetEnvironmentVariable("PI_PROFILE", null);
            var ids = McpHarnessInstaller.Discover().Select(target => target.Id).ToArray();
            Require(ids.Contains("opencode") && ids.Contains("omp"),
                "Harness discovery finds OpenCode global config and the default OMP agent config");
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", oldXdg);
            Environment.SetEnvironmentVariable("PI_CONFIG_DIR", oldPi);
            Environment.SetEnvironmentVariable("OMP_PROFILE", oldProfile);
            Environment.SetEnvironmentVariable("PI_PROFILE", oldPiProfile);
        }
    }
    private static void CheckCodex(string root)
    {
        var path = Path.Combine(root, "codex", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            model = "test"
            [mcp_servers.other]
            url = "http://127.0.0.1:1111/mcp"

            [mcp_servers.embeddesk]
            url = "http://127.0.0.1:1/old"
            """);
        var target = new McpHarnessTarget("codex", McpHarnessKind.Codex, "Codex", "test", path, false);
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        var installed = File.ReadAllText(path);
        Require(Count(installed, "[mcp_servers.embeddesk]") == 1
            && installed.Contains("[mcp_servers.other]", StringComparison.Ordinal)
            && installed.Contains(TestEndpoint, StringComparison.Ordinal)
            && installed.Contains(TestToken, StringComparison.Ordinal),
            "Codex installer replaces only EmbedDesk and preserves other servers");
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        Require(Count(File.ReadAllText(path), "[mcp_servers.embeddesk]") == 1,
            "Codex installer is idempotent");
        McpHarnessInstaller.Remove(target);
        var removed = File.ReadAllText(path);
        Require(!removed.Contains("[mcp_servers.embeddesk]", StringComparison.Ordinal)
            && removed.Contains("[mcp_servers.other]", StringComparison.Ordinal),
            "Codex remover keeps unrelated configuration");
    }

    private static void CheckClaude(string root)
    {
        var path = Path.Combine(root, "claude", ".claude.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "theme": "dark",
              "mcpServers": {
                "rea": { "type": "stdio", "command": "cmd", "args": ["/c", "rea"] }
              }
            }
            """);
        var target = new McpHarnessTarget("claude", McpHarnessKind.ClaudeCode, "Claude", "test", path, false);
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        var installed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var servers = installed["mcpServers"]!.AsObject();
        Require((string?)installed["theme"] == "dark" && servers.ContainsKey("rea")
            && (string?)servers["embeddesk"]?["url"] == TestEndpoint
            && (string?)servers["embeddesk"]?["headers"]?["Authorization"] == "Bearer " + TestToken,
            "Claude Code installer preserves unrelated settings and writes an HTTP MCP entry");
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        Require(JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!.AsObject().Count == 2,
            "Claude Code installer is idempotent");
        McpHarnessInstaller.Remove(target);
        var removed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Require(!removed["mcpServers"]!.AsObject().ContainsKey("embeddesk")
            && removed["mcpServers"]!.AsObject().ContainsKey("rea") && (string?)removed["theme"] == "dark",
            "Claude Code remover keeps unrelated settings");
    }

    private static void CheckDsh(string root)
    {
        var dshHome = Path.Combine(root, "dsh-home");
        var profile = Path.Combine(dshHome, "profiles", "web");
        Directory.CreateDirectory(profile);
        var patch = Path.Combine(profile, "cordis.patch.yml");
        File.WriteAllText(patch, """
            - insert:
                - id: existing-plugin
                  name: 'example/plugin'
            """);
        var credentials = Path.Combine(dshHome, ".credentials.yaml");
        File.WriteAllText(credentials, """
            version: 1
            refs:
              OTHER_TOKEN: "keep"
            """);
        var target = new McpHarnessTarget("dsh:web", McpHarnessKind.DeepSeekHarness, "DSH", "test", patch,
            false, "web", dshHome);
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        var patchText = File.ReadAllText(patch);
        var credentialText = File.ReadAllText(credentials);
        Require(Count(patchText, "# >>> EmbedDesk MCP (managed) >>>") == 1
            && patchText.Contains("id: embeddesk-mcp", StringComparison.Ordinal)
            && patchText.Contains("id: existing-plugin", StringComparison.Ordinal)
            && credentialText.Contains("version: 1", StringComparison.Ordinal)
            && credentialText.Contains("OTHER_TOKEN", StringComparison.Ordinal)
            && credentialText.Contains("EMBEDDESK_MCP_TOKEN", StringComparison.Ordinal)
            && credentialText.Contains(TestToken, StringComparison.Ordinal),
            "DSH installer writes one server row and one owner-only credential while preserving other data");
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        Require(Count(File.ReadAllText(patch), "# >>> EmbedDesk MCP (managed) >>>") == 1
            && Count(File.ReadAllText(credentials), "EMBEDDESK_MCP_TOKEN:") == 1,
            "DSH installer is idempotent");
        McpHarnessInstaller.Remove(target);
        var removedPatch = File.ReadAllText(patch);
        var removedCredentials = File.ReadAllText(credentials);
        Require(!removedPatch.Contains("embeddesk-mcp", StringComparison.Ordinal)
            && removedPatch.Contains("id: existing-plugin", StringComparison.Ordinal)
            && !removedCredentials.Contains("EMBEDDESK_MCP_TOKEN", StringComparison.Ordinal)
            && removedCredentials.Contains("OTHER_TOKEN", StringComparison.Ordinal),
            "DSH remover keeps other plugins and credentials");
    }

    private static void CheckOpenCode(string root)
    {
        var path = Path.Combine(root, "opencode", "opencode.jsonc");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              // Keep this comment in the source fixture.
              "theme": "dark",
              "mcp": {
                "servers": {
                  "other": { "type": "remote", "url": "http://127.0.0.1:1111/mcp" }
                }
              }
            }
            """);
        var target = new McpHarnessTarget("opencode", McpHarnessKind.OpenCode, "OpenCode", "test", path, false);
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        var installed = JsonNode.Parse(File.ReadAllText(path), null, JsonOptions())!.AsObject();
        var servers = installed["mcp"]!["servers"]!.AsObject();
        Require((string?)installed["theme"] == "dark" && servers.ContainsKey("other")
            && (string?)servers["embeddesk"]?["type"] == "remote"
            && (string?)servers["embeddesk"]?["url"] == TestEndpoint
            && (bool?)servers["embeddesk"]?["oauth"] == false
            && (string?)servers["embeddesk"]?["headers"]?["Authorization"] == "Bearer " + TestToken,
            "OpenCode installer preserves unrelated settings and writes a remote MCP entry");
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        Require(JsonNode.Parse(File.ReadAllText(path), null, JsonOptions())!["mcp"]!["servers"]!.AsObject().Count == 2,
            "OpenCode installer is idempotent");
        McpHarnessInstaller.Remove(target);
        var removed = JsonNode.Parse(File.ReadAllText(path), null, JsonOptions())!.AsObject();
        Require(!removed["mcp"]!["servers"]!.AsObject().ContainsKey("embeddesk")
            && removed["mcp"]!["servers"]!.AsObject().ContainsKey("other") && (string?)removed["theme"] == "dark",
            "OpenCode remover keeps unrelated settings");
    }

    private static void CheckOmp(string root)
    {
        var path = Path.Combine(root, "omp", "agent", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "mcpServers": {
                "other": { "type": "stdio", "command": "cmd", "args": ["/c", "other"] }
              },
              "disabledServers": ["embeddesk", "another"]
            }
            """);
        var target = new McpHarnessTarget("omp", McpHarnessKind.Omp, "OMP", "test", path, false);
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        var installed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var servers = installed["mcpServers"]!.AsObject();
        Require(servers.ContainsKey("other")
            && (string?)servers["embeddesk"]?["type"] == "http"
            && (string?)servers["embeddesk"]?["url"] == TestEndpoint
            && (string?)servers["embeddesk"]?["headers"]?["Authorization"] == "Bearer " + TestToken
            && installed["disabledServers"]!.AsArray().All(item => (string?)item != "embeddesk")
            && installed["disabledServers"]!.AsArray().Any(item => (string?)item == "another"),
            "OMP installer preserves unrelated settings and enables the HTTP MCP entry");
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        Require(JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!.AsObject().Count == 2,
            "OMP installer is idempotent");
        McpHarnessInstaller.Remove(target);
        var removed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Require(!removed["mcpServers"]!.AsObject().ContainsKey("embeddesk")
            && removed["mcpServers"]!.AsObject().ContainsKey("other"),
            "OMP remover keeps unrelated settings");
    }

    private static JsonDocumentOptions JsonOptions() => new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private const string TestEndpoint = "http://127.0.0.1:38471/mcp";
    private const string TestToken = "test-harness-token-0123456789";

    private static int Count(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}