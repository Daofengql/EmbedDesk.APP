using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Harness;

namespace EmbedDesk.App.SmokeTests;

internal static class McpHarnessChecks
{
    internal static async Task RunAsync(MainWindowViewModel viewModel)
    {
        Run();
        await CheckSettingsUiAsync(viewModel);
    }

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
            CheckAntigravity(directory);
            CheckSkills(directory);
            CheckDiscovery(directory);
            Console.WriteLine("PASS Codex, Claude Code, DSH, OpenCode, OMP and Antigravity MCP + Skill configuration installers preserve unrelated settings");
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

            var agyHome = Path.Combine(root, "discovery-agy-modern");
            var agyModern = Path.Combine(agyHome, ".gemini", "config", "mcp_config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(agyModern)!);
            File.WriteAllText(agyModern, """{"mcpServers":{"embeddesk":{"url":"http://127.0.0.1:38471/mcp"}}}""");
            var modernTarget = McpHarnessInstaller.DiscoverFromHome(agyHome).FirstOrDefault(target => target.Id == "antigravity");
            Require(modernTarget is { Kind: McpHarnessKind.Antigravity, Configured: true, SupportsSkill: true, SkillConfigured: false }
                && modernTarget.ConfigPath == agyModern
                && modernTarget.SkillPath == Path.Combine(agyHome, ".gemini", "config", "skills", "embeddesk", "SKILL.md"),
                "Harness discovery finds Antigravity modern ~/.gemini/config/mcp_config.json and skill target");

            var agyLegacyHome = Path.Combine(root, "discovery-agy-legacy");
            var agyLegacy = Path.Combine(agyLegacyHome, ".gemini", "antigravity", "mcp_config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLegacy)!);
            File.WriteAllText(agyLegacy, "{}");
            var legacyTarget = McpHarnessInstaller.DiscoverFromHome(agyLegacyHome).FirstOrDefault(target => target.Id == "antigravity");
            Require(legacyTarget is { Kind: McpHarnessKind.Antigravity, Configured: false, SupportsSkill: true }
                && legacyTarget.ConfigPath == agyLegacy
                && legacyTarget.SkillPath == Path.Combine(agyLegacyHome, ".gemini", "antigravity", "skills", "embeddesk", "SKILL.md"),
                "Harness discovery falls back to unmigrated ~/.gemini/antigravity/mcp_config.json and skill target");

            File.WriteAllText(Path.Combine(agyLegacyHome, ".gemini", "antigravity", ".migrated"), string.Empty);
            var migratedTarget = McpHarnessInstaller.DiscoverFromHome(agyLegacyHome).FirstOrDefault(target => target.Id == "antigravity");
            Require(migratedTarget is { Kind: McpHarnessKind.Antigravity }
                && migratedTarget.ConfigPath == Path.Combine(agyLegacyHome, ".gemini", "config", "mcp_config.json")
                && migratedTarget.SkillPath == Path.Combine(agyLegacyHome, ".gemini", "config", "skills", "embeddesk", "SKILL.md"),
                "Harness discovery targets ~/.gemini/config/mcp_config.json once .migrated marker exists");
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

    private static void CheckAntigravity(string root)
    {
        var path = Path.Combine(root, "antigravity", ".gemini", "config", "mcp_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              // Existing comment should be safely tolerated on read.
              "mcpServers": {
                "sqlite-helper": { "command": "sqlite-mcp-server", "args": ["test.db"] },
              }
            }
            """);
        var target = new McpHarnessTarget("antigravity", McpHarnessKind.Antigravity, "Antigravity (agy)", "test", path, false);
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        var installed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var servers = installed["mcpServers"]!.AsObject();
        Require(servers.ContainsKey("sqlite-helper")
            && (string?)servers["embeddesk"]?["url"] == TestEndpoint
            && (string?)servers["embeddesk"]?["headers"]?["Authorization"] == "Bearer " + TestToken,
            "Antigravity installer preserves unrelated servers and writes Streamable HTTP MCP entry");
        McpHarnessInstaller.Install(target, TestEndpoint, TestToken);
        Require(JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!.AsObject().Count == 2,
            "Antigravity installer is idempotent");
        McpHarnessInstaller.Remove(target);
        var removed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Require(!removed["mcpServers"]!.AsObject().ContainsKey("embeddesk")
            && removed["mcpServers"]!.AsObject().ContainsKey("sqlite-helper"),
            "Antigravity remover keeps unrelated servers");
    }

    private static void CheckSkills(string root)
    {
        var skillHome = Path.Combine(root, "skills-home");
        Directory.CreateDirectory(Path.Combine(skillHome, ".codex"));
        File.WriteAllText(Path.Combine(skillHome, ".codex", "config.toml"), "");
        File.WriteAllText(Path.Combine(skillHome, ".claude.json"), "{}");
        Directory.CreateDirectory(Path.Combine(skillHome, ".gemini", "config"));
        Directory.CreateDirectory(Path.Combine(skillHome, ".config", "opencode"));
        File.WriteAllText(Path.Combine(skillHome, ".config", "opencode", "opencode.json"), "{}");
        Directory.CreateDirectory(Path.Combine(skillHome, ".omp", "agent"));
        File.WriteAllText(Path.Combine(skillHome, ".omp", "agent", "mcp.json"), "{}");

        var oldXdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var oldCodex = Environment.GetEnvironmentVariable("CODEX_HOME");
        var oldPi = Environment.GetEnvironmentVariable("PI_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(skillHome, ".config"));
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(skillHome, ".codex"));
            Environment.SetEnvironmentVariable("PI_CONFIG_DIR", Path.Combine(skillHome, ".omp"));
            var targets = McpHarnessInstaller.DiscoverFromHome(skillHome);
            foreach (var id in new[] { "codex", "claude-code", "antigravity", "opencode" })
            {
                var target = targets.First(t => t.Id == id);
                Require(target.SupportsSkill && !target.SkillConfigured && !string.IsNullOrWhiteSpace(target.SkillPath),
                    $"Harness {id} exposes companion SKILL.md target");
                var siblingSkill = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(target.SkillPath!)!)!, "other-skill", "SKILL.md");
                Directory.CreateDirectory(Path.GetDirectoryName(siblingSkill)!);
                File.WriteAllText(siblingSkill, "other");
                var installed = McpHarnessInstaller.InstallSkill(target);
                var content = File.ReadAllText(target.SkillPath!);
                Require(installed.SkillConfigured && content.Contains("name: embeddesk", StringComparison.Ordinal)
                    && content.Contains("remote_exec", StringComparison.Ordinal),
                    $"Skill installer writes embeddesk/SKILL.md for {id}");
                McpHarnessInstaller.InstallSkill(installed);
                var skillFolder = Path.GetDirectoryName(target.SkillPath!)!;
                var removed = McpHarnessInstaller.RemoveSkill(installed);
                Require(!removed.SkillConfigured && !File.Exists(target.SkillPath!) && !Directory.Exists(skillFolder) && File.Exists(siblingSkill),
                    $"Skill remover deletes embeddesk/SKILL.md and empty folder while preserving sibling skills for {id}");
            }

            var ompTarget = targets.First(t => t.Id == "omp");
            var rejected = false;
            try { McpHarnessInstaller.InstallSkill(ompTarget); }
            catch (InvalidOperationException) { rejected = true; }
            Require(!ompTarget.SupportsSkill && rejected, "Unsupported harness rejects Skill installation cleanly");
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", oldXdg);
            Environment.SetEnvironmentVariable("CODEX_HOME", oldCodex);
            Environment.SetEnvironmentVariable("PI_CONFIG_DIR", oldPi);
        }
    }

    private static async Task CheckSettingsUiAsync(MainWindowViewModel viewModel)
    {
        var window = new SettingsWindow(viewModel);
        window.Show();
        await window.ProbeTask;
        var tabs = (TabControl)window.FindName("SettingsTabs");
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().First(tab => Equals(tab.Header, "AI / MCP"));
        window.UpdateLayout();
        var scroll = Descendant<ScrollViewer>((DependencyObject)tabs.SelectedContent);
        scroll?.ScrollToBottom();
        window.UpdateLayout();
        await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-settings-mcp-default.png");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        scroll?.ScrollToBottom();
        window.UpdateLayout();
        await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-settings-mcp-minimum.png");
        var skillBox = (CheckBox)window.FindName("InstallMcpSkillBox");
        var targets = (System.Windows.Controls.ComboBox)window.FindName("McpHarnessTargetBox");
        Require(skillBox is not null && targets is not null, "Settings window exposes MCP harness and companion Skill controls");
        window.Close();
    }

    private static T? Descendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        if (root is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Descendant<T>(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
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