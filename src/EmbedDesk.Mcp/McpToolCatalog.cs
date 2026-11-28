using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EmbedDesk.Mcp;

/// <summary>Exposes only the capability groups explicitly enabled by the local user.</summary>
public sealed class McpToolCatalog
{
    private readonly IMcpAutomationHost _host;
    private readonly McpServerSettings _settings;

    public McpToolCatalog(IMcpAutomationHost host, McpServerSettings settings)
    {
        _host = host;
        _settings = settings.Clone();
        _settings.Normalize();
    }

    public McpServerPrimitiveCollection<McpServerTool> Create()
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        Add(tools, nameof(McpAutomationTools.AppStatusAsync), "app_status", "Return EmbedDesk MCP status and enabled capabilities.", readOnly: true);
        Add(tools, nameof(McpAutomationTools.SessionListAsync), "session_list", "List live serial, network and terminal sessions with their sequence cursors.", readOnly: true);

        if (_settings.Enabled)
        {
            Add(tools, nameof(McpAutomationTools.SerialListPortsAsync), "serial_list_ports", "List local and application-managed serial ports.", readOnly: true);
            Add(tools, nameof(McpAutomationTools.SerialOpenAsync), "serial_open", "Open a serial port in a visible debug tab and return its session id. Prefer this over shell commands that open COM directly.");
            Add(tools, nameof(McpAutomationTools.SerialReadAsync), "serial_read", "Read serial RX/TX chunks after a monotonic sequence cursor. Reads do not block writes when wait_ms is zero.", readOnly: true);
            if (_settings.AllowSerialWrites)
            {
                Add(tools, nameof(McpAutomationTools.SerialWriteAsync), "serial_write", "Write UTF-8, hex or base64 data to a live serial session. request_id prevents accidental duplicate sends.");
                Add(tools, nameof(McpAutomationTools.SerialSetControlLinesAsync), "serial_set_control_lines", "Set DTR and RTS on a live local serial session.");
            }
            Add(tools, nameof(McpAutomationTools.SerialCloseAsync), "serial_close", "Close a serial session and release its COM resource.");

            Add(tools, nameof(McpAutomationTools.TransportOpenAsync), "transport_open", "Open a TCP, UDP or MQTT transport session in a visible debug tab.");
            Add(tools, nameof(McpAutomationTools.TransportReadAsync), "transport_read", "Read transport RX/TX chunks after a monotonic sequence cursor.", readOnly: true);
            if (_settings.AllowTransportWrites)
                Add(tools, nameof(McpAutomationTools.TransportWriteAsync), "transport_write", "Write bytes to a live transport session. Use remote_endpoint for server transports when targeting one peer.");
            Add(tools, nameof(McpAutomationTools.TransportCloseAsync), "transport_close", "Close a transport session.");
            Add(tools, nameof(McpAutomationTools.MqttOpenAsync), "mqtt_open", "Open a full MQTT client session with multi-topic subscriptions, TLS, authentication and protocol options.");
            Add(tools, nameof(McpAutomationTools.MqttSubscriptionsAsync), "mqtt_subscriptions", "List active MQTT subscriptions.", readOnly: true);
            Add(tools, nameof(McpAutomationTools.MqttSubscribeAsync), "mqtt_subscribe", "Add or update MQTT topic subscriptions.");
            if (_settings.AllowTransportWrites)
                Add(tools, nameof(McpAutomationTools.MqttPublishAsync), "mqtt_publish", "Publish to an MQTT topic with QoS, retain and request_id protection.");
            Add(tools, nameof(McpAutomationTools.MqttUnsubscribeAsync), "mqtt_unsubscribe", "Remove MQTT topic subscriptions.", destructive: true, idempotent: true);

            Add(tools, nameof(McpAutomationTools.DeviceStatusAsync), "device_status", "Return connection-center online state, published services, peers and mapping status.", readOnly: true);
            if (_settings.AllowDeviceControl)
            {
                Add(tools, nameof(McpAutomationTools.DeviceStartAsync), "device_start", "Bring the connection center online using the saved relay profile and credentials.");
                Add(tools, nameof(McpAutomationTools.DeviceStopAsync), "device_stop", "Take the connection center offline and close active device peers and mappings.");
                Add(tools, nameof(McpAutomationTools.DeviceApproveAsync), "device_approve", "Approve or reject one pending incoming device authorization by session id.");
                Add(tools, nameof(McpAutomationTools.DeviceDisconnectAsync), "device_disconnect", "Disconnect one active device peer by session id.");
            }
            Add(tools, nameof(McpAutomationTools.TerminalProfilesAsync), "terminal_profiles", "List saved SSH and Telnet profiles and the local Shell target without exposing stored credentials.", readOnly: true);
            if (_settings.AllowAppManagement)
            {
                Add(tools, nameof(McpAutomationTools.AppLogsReadAsync), "app_logs_read", "Read bounded application log entries after a monotonic sequence cursor.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.AppLogsClearAsync), "app_logs_clear", "Clear the in-memory application log window.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.RemoteProfilesAsync), "remote_profiles", "List saved SSH, Telnet, RDP, VNC and S3 connection profiles without exposing credentials.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RemoteProfileSaveAsync), "remote_profile_save", "Create or update one non-secret remote connection profile. Existing passwords and credential references are preserved.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.RemoteProfileDeleteAsync), "remote_profile_delete", "Delete one saved remote connection profile and its saved S3 credential reference.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.RemoteCredentialPromptAsync), "remote_profile_credential_prompt", "Open a local user prompt for a password, private-key passphrase or S3 credential without exposing it to MCP.");
                Add(tools, nameof(McpAutomationTools.SshKeysAsync), "ssh_keys", "List private-key file paths registered for SSH profiles without reading key contents.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.SshKeyAddAsync), "ssh_key_add", "Register an existing local private-key file path for SSH profiles without reading its contents.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.SshKeyRemoveAsync), "ssh_key_remove", "Remove one private-key file path from the SSH key list without deleting the file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.StcpTunnelsAsync), "stcp_tunnels", "List saved STCP service and visitor profiles without exposing shared secrets.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.StcpTunnelSaveAsync), "stcp_tunnel_save", "Create or update one STCP profile. A blank secret preserves the stored value or generates a new one for a new profile.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.StcpTunnelDeleteAsync), "stcp_tunnel_delete", "Delete one saved STCP profile and its shared secret.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.ConfigurationExportAsync), "configuration_export", "Export non-secret connection profiles and tunnel settings to an atomic JSON file.");
                Add(tools, nameof(McpAutomationTools.ConfigurationImportAsync), "configuration_import", "Validate and merge a non-secret EmbedDesk configuration JSON file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsProfilesAsync), "hosts_profiles", "List local Hosts management profiles and draft rules.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.HostsProfileSaveAsync), "hosts_profile_save", "Create or replace one local Hosts draft profile without changing the system Hosts file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsProfileDeleteAsync), "hosts_profile_delete", "Delete one local Hosts draft profile without changing the system Hosts file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsExportAsync), "hosts_export", "Export local Hosts draft profiles without exporting the system Hosts file.");
                Add(tools, nameof(McpAutomationTools.HostsImportAsync), "hosts_import", "Import and validate local Hosts draft profiles without changing the system Hosts file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsBackupsAsync), "hosts_backups", "List backup files created before EmbedDesk Hosts changes.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.NetworkPresetsAsync), "network_presets", "List saved TCP, UDP and MQTT connection presets.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.NetworkPresetSaveAsync), "network_preset_save", "Create or update one TCP, UDP or MQTT connection preset.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.NetworkPresetDeleteAsync), "network_preset_delete", "Delete one saved network connection preset.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.SerialBridgePresetsAsync), "serial_bridge_presets", "List saved network serial bridge client presets.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.SerialBridgePresetSaveAsync), "serial_bridge_preset_save", "Create or update one network serial bridge client preset.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.SerialBridgePresetDeleteAsync), "serial_bridge_preset_delete", "Delete one saved network serial bridge client preset.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DebugPresetsAsync), "debug_presets", "List saved debug assistant connection presets.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.DebugPresetSaveAsync), "debug_preset_save", "Create or update one serial, TCP or UDP debug assistant preset.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DebugPresetDeleteAsync), "debug_preset_delete", "Delete one saved debug assistant connection preset.", destructive: true, idempotent: true);
            }
            Add(tools, nameof(McpAutomationTools.TerminalOpenAsync), "terminal_open", "Open a configured SSH or Telnet profile, or use profile_name=local for the local Shell.");
            Add(tools, nameof(McpAutomationTools.TerminalReadAsync), "terminal_read", "Read terminal RX/TX chunks after a sequence cursor. Use sequence from terminal_write to avoid reading the write echo.");
            if (_settings.AllowTerminalWrites)
            {
                Add(tools, nameof(McpAutomationTools.TerminalWriteAsync), "terminal_write", "Write interactive terminal input. SSH and Telnet streams are full-duplex: writes and reads use separate operations and sequence cursors.");
                Add(tools, nameof(McpAutomationTools.TerminalResizeAsync), "terminal_resize", "Resize an interactive terminal PTY.");
            }
            if (_settings.AllowRemoteExec)
                Add(tools, nameof(McpAutomationTools.RemoteExecAsync), "remote_exec", "Execute one non-interactive command through an SSH session and return stdout, stderr and exit code.");
            Add(tools, nameof(McpAutomationTools.TerminalCloseAsync), "terminal_close", "Close a terminal session and release its network connection.");

            if (_settings.AllowRemoteFiles)
            {
                Add(tools, nameof(McpAutomationTools.RemoteFilesListAsync), "remote_fs_list", "List one directory in an open SSH session.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RemoteFileReadTextAsync), "remote_fs_read_text", "Read a bounded UTF-8 text file from an open SSH session.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RemoteFileDownloadStartAsync), "remote_fs_download_start", "Start a cancellable SSH file download with atomic local publication.");
            }
            if (_settings.AllowRemoteFileWrites)
            {
                Add(tools, nameof(McpAutomationTools.RemoteFileWriteTextAsync), "remote_fs_write_text", "Upload bounded UTF-8, hex or base64 text to an SSH file. overwrite defaults to false and request_id makes retries safe. File deletion is not exposed.");
                Add(tools, nameof(McpAutomationTools.RemoteDirectoryCreateAsync), "remote_fs_mkdir", "Create one directory in an open SSH session. Existing directories are idempotent; file deletion is not exposed.");
                Add(tools, nameof(McpAutomationTools.RemoteFileUploadStartAsync), "remote_fs_upload_start", "Start a cancellable SSH file upload with optional overwrite.");
            }
            if (_settings.AllowRemoteFiles || _settings.AllowRemoteFileWrites)
            {
                Add(tools, nameof(McpAutomationTools.RemoteFileTaskStatusAsync), "remote_fs_task_status", "Read a task-managed SSH file transfer.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RemoteFileTaskCancelAsync), "remote_fs_task_cancel", "Cancel a task-managed SSH file transfer.", destructive: true, idempotent: true);
            }
            if (_settings.AllowHighRiskOperations)
            {
                if (_settings.AllowLanFiles)
                    Add(tools, nameof(McpAutomationTools.LanStartServerAsync), "lan_files_start_server", "Expose one local directory through the LAN file server after high-risk confirmation.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.SerialForceOpenAsync), "serial_force_open", "Inspect foreign COM handles, release confirmed handles, and open the port in a visible serial tab. This bypasses the normal in-app manual risk confirmation.", destructive: true);
                if (_settings.AllowDeviceControl)
                {
                    Add(tools, nameof(McpAutomationTools.DeviceServiceSetAsync), "device_service_set", "Create or update one local shared serial, TCP or UDP service.", destructive: true, idempotent: true);
                    Add(tools, nameof(McpAutomationTools.DeviceServiceDeleteAsync), "device_service_delete", "Stop publishing and permanently remove one local shared service.", destructive: true, idempotent: true);
                    Add(tools, nameof(McpAutomationTools.DeviceVirtualSerialPairsAsync), "device_virtual_serial_pairs", "List com0com serial pairs usable for remote serial mappings.", readOnly: true);
                    Add(tools, nameof(McpAutomationTools.MappingListAsync), "mapping_list", "List saved TCP/UDP/serial mapping rules and their live state.", readOnly: true);
                    Add(tools, nameof(McpAutomationTools.MappingSetAsync), "mapping_set", "Create or enable one TCP, UDP or com0com serial mapping, or disable a matching saved rule.", destructive: true, idempotent: true);
                    Add(tools, nameof(McpAutomationTools.MappingDeleteAsync), "mapping_delete", "Stop and permanently delete one saved mapping rule.", destructive: true, idempotent: true);
                }
                if (_settings.AllowS3 && _settings.AllowRemoteFileWrites)
                    Add(tools, nameof(McpAutomationTools.S3DeleteAsync), "s3_delete", "Permanently delete one S3 object after high-risk confirmation.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsStatusAsync), "hosts_status", "Read the EmbedDesk-managed Windows Hosts block.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.HostsApplyAsync), "hosts_apply", "Replace the EmbedDesk-managed Windows Hosts block after creating a full backup.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsRemoveAsync), "hosts_remove", "Remove the EmbedDesk-managed Windows Hosts block after creating a full backup.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.HostsRestoreAsync), "hosts_restore_backup", "Restore one Hosts backup after creating another full safety backup.", destructive: true, idempotent: true);
                if (_settings.AllowRemoteFileWrites)
                {
                    Add(tools, nameof(McpAutomationTools.RemoteFileDeleteAsync), "remote_fs_delete", "Permanently delete one remote file or empty directory through SFTP.", destructive: true, idempotent: true);
                    Add(tools, nameof(McpAutomationTools.RemoteFileRenameAsync), "remote_fs_rename", "Rename or move one remote file or directory through SFTP.", destructive: true, idempotent: true);
                }
                Add(tools, nameof(McpAutomationTools.MediaListAsync), "media_list", "List non-system removable USB, SD and MMC disks eligible for raw image writing.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.MediaWriteImageAsync), "media_write_image", "Overwrite one removable disk with a raw image and verify it by identity and SHA-256.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.MediaFormatFat32Async), "media_format_fat32", "Erase and format one removable disk as FAT32.", destructive: true, idempotent: true);
            }
            if (_settings.AllowDesktopScreenshots || _settings.AllowDesktopInput)
            {
                Add(tools, nameof(McpAutomationTools.DesktopProfilesAsync), "desktop_profiles", "List saved VNC profiles available to desktop automation.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.DesktopOpenAsync), "desktop_open", "Open a VNC profile in a visible remote-desktop tab and return its automation session id.");
                Add(tools, nameof(McpAutomationTools.DesktopCloseAsync), "desktop_close", "Close a VNC desktop tab and release its connection.");
            }
            if (_settings.AllowDesktopScreenshots)
                Add(tools, nameof(McpAutomationTools.DesktopScreenshotAsync), "desktop_screenshot", "Capture the current VNC framebuffer as an MCP image. Coordinates and dimensions use remote desktop pixels.", readOnly: true);
            if (_settings.AllowDesktopInput)
            {
                Add(tools, nameof(McpAutomationTools.DesktopPointerAsync), "desktop_pointer", "Move, press, release, double-click or scroll the VNC pointer using remote pixel coordinates.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DesktopClickAsync), "desktop_click", "Click VNC at remote pixel coordinates with left, middle or right button.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DesktopKeyAsync), "desktop_key", "Send one VNC key press, key-down or key-up event.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DesktopHotkeyAsync), "desktop_hotkey", "Press a VNC key combination such as ctrl+alt+delete.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DesktopTextAsync), "desktop_text", "Type UTF-8 text into the active VNC desktop.", destructive: true, idempotent: true);
            }
            if (_settings.AllowIperf3)
            {
                Add(tools, nameof(McpAutomationTools.Iperf3RunAsync), "iperf3_run", "Run one managed iperf3 TCP or UDP throughput test against a reachable iperf3 server.", destructive: true);
                Add(tools, nameof(McpAutomationTools.Iperf3ServerStartAsync), "iperf3_server_start", "Start a managed iperf3 server on a local listen address and return its session id.", destructive: true);
                Add(tools, nameof(McpAutomationTools.Iperf3ServerStatusAsync), "iperf3_server_status", "Return progress, last result and state for an MCP-managed iperf3 server.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.Iperf3ServerStopAsync), "iperf3_server_stop", "Stop an MCP-managed iperf3 server.", destructive: true, idempotent: true);
            }
            if (_settings.AllowS3)
            {
                Add(tools, nameof(McpAutomationTools.S3ProfilesAsync), "s3_profiles", "List saved S3 profiles without exposing credentials.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.S3ListBucketsAsync), "s3_list_buckets", "List buckets for one saved S3 profile.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.S3ListObjectsAsync), "s3_list_objects", "List one S3 prefix with continuation-token paging.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.S3DownloadStartAsync), "s3_download_start", "Start a cancellable S3 object download to a local file and return a task id.");
                Add(tools, nameof(McpAutomationTools.S3TaskStatusAsync), "s3_task_status", "Read progress and the terminal result of an S3 transfer task.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.S3TaskCancelAsync), "s3_task_cancel", "Request cancellation of an S3 transfer task.", destructive: true, idempotent: true);
                if (_settings.AllowRemoteFileWrites)
                    Add(tools, nameof(McpAutomationTools.S3UploadStartAsync), "s3_upload_start", "Start a cancellable local-file upload to an S3 object and return a task id.", destructive: true);
            }
            if (_settings.AllowDownloads)
            {
                Add(tools, nameof(McpAutomationTools.DownloadAddAsync), "download_add", "Add HTTP/HTTPS downloads to the visible download manager and return task ids.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DownloadListAsync), "download_list", "List download progress, state and destination files.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.DownloadPauseAsync), "download_pause", "Pause one active or queued download.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DownloadResumeAsync), "download_resume", "Resume one paused, failed or canceled download.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DownloadCancelAsync), "download_cancel", "Cancel one download and remove its partial temporary file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.DownloadClearFinishedAsync), "download_clear_finished", "Remove completed, canceled and failed download records.", destructive: true, idempotent: true);
            }
            if (_settings.AllowLanFiles)
            {
                Add(tools, nameof(McpAutomationTools.LanServerStatusAsync), "lan_files_status", "Return the current LAN file server state and endpoints.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.LanStopServerAsync), "lan_files_stop_server", "Stop the shared LAN file server.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.LanDiscoverAsync), "lan_files_discover", "Discover LAN file servers through UDP broadcast.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.LanListAsync), "lan_files_list", "List a directory on a LAN file server.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.LanDownloadStartAsync), "lan_files_download_start", "Start a resumable LAN file download task.");
                if (_settings.AllowRemoteFileWrites)
                    Add(tools, nameof(McpAutomationTools.LanUploadStartAsync), "lan_files_upload_start", "Start a resumable LAN file upload task.", destructive: true);
                Add(tools, nameof(McpAutomationTools.LanTaskStatusAsync), "lan_files_task_status", "Read a LAN file transfer task.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.LanTaskCancelAsync), "lan_files_task_cancel", "Cancel a LAN file transfer while retaining resumable data.", destructive: true, idempotent: true);
            }
            if (_settings.AllowPidTools)
            {
                Add(tools, nameof(McpAutomationTools.PidOpenAsync), "pid_open", "Open a visible PID debug tab over serial, TCP or UDP and connect it.");
                Add(tools, nameof(McpAutomationTools.PidSnapshotAsync), "pid_snapshot", "Read five-channel PID targets, actual values, parameters and sample counts.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.PidSetParametersAsync), "pid_set_parameters", "Send PID coefficients to one channel.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.PidSetTargetAsync), "pid_set_target", "Send a target value to one PID channel.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.PidSetPeriodAsync), "pid_set_period", "Send a control period to one PID channel.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.PidControlAsync), "pid_control", "Start, stop or reset one PID channel.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.PidClearAsync), "pid_clear_samples", "Clear locally retained PID samples.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.PidExportAsync), "pid_export_csv", "Export retained PID samples to a CSV file.");
                Add(tools, nameof(McpAutomationTools.PidCloseAsync), "pid_close", "Close an MCP PID debug tab.", destructive: true, idempotent: true);
            }
            if (_settings.AllowTlsCertificateTools)
            {
                Add(tools, nameof(McpAutomationTools.TlsGenerateKeyAsync), "tls_generate_key", "Generate a private/public key pair and write only file paths to MCP output.");
                Add(tools, nameof(McpAutomationTools.TlsGenerateCsrAsync), "tls_generate_csr", "Generate a key pair and certificate signing request, writing certificate material to files.");
                Add(tools, nameof(McpAutomationTools.TlsGenerateCertificateAsync), "tls_generate_certificate", "Generate a self-signed certificate and key files with explicit SAN and usage settings.");
                Add(tools, nameof(McpAutomationTools.TlsIssueCertificateAsync), "tls_issue_certificate", "Issue an end-entity certificate from a CSR and local CA files.");
                Add(tools, nameof(McpAutomationTools.TlsInspectCertificateAsync), "tls_inspect_certificate", "Inspect a local PEM or DER certificate without changing trust stores.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.TlsImportPkcs12Async), "tls_import_pkcs12", "Import a PKCS#12 file into separate certificate and private-key files.");
                Add(tools, nameof(McpAutomationTools.TlsExportPkcs12Async), "tls_export_pkcs12", "Export a certificate and private key to PKCS#12, generating a password when omitted.");
            }
            if (_settings.AllowRecordingTools)
            {
                Add(tools, nameof(McpAutomationTools.RecordingSourcesAsync), "recording_sources", "List live serial and network sessions that can be recorded.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RecordingStartAsync), "recording_start", "Start recording one live serial or network session to a bounded .edbgtrace file.");
                Add(tools, nameof(McpAutomationTools.RecordingStopAsync), "recording_stop", "Stop a recording and finalize the .edbgtrace file.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.RecordingStatusAsync), "recording_status", "Read recording or replay task progress and terminal state.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RecordingInspectAsync), "recording_inspect", "Validate and inspect a .edbgtrace file without replaying it.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.RecordingExportAsync), "recording_export_source", "Export the bounded retained history of one live session to .edbgtrace.");
                Add(tools, nameof(McpAutomationTools.RecordingReplayAsync), "recording_replay", "Replay a .edbgtrace file with original timing, optionally resending TX to a live serial session.", destructive: true);
                Add(tools, nameof(McpAutomationTools.RecordingCancelAsync), "recording_cancel", "Cancel a recording or replay task and wait for cleanup.", destructive: true, idempotent: true);
            }
            if (_settings.AllowBinaryEditor)
            {
                Add(tools, nameof(McpAutomationTools.BinaryOpenAsync), "binary_open", "Open a file in a visible paged binary editor and return its session id.");
                Add(tools, nameof(McpAutomationTools.BinaryStatusAsync), "binary_status", "Read binary editor file length, modified-byte count and undo state.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.BinaryReadAsync), "binary_read", "Read a bounded byte range from an open binary editor.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.BinarySearchAsync), "binary_search", "Search hex, base64 or UTF-8 bytes in an open binary editor.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.BinaryReplaceAsync), "binary_replace", "Overwrite 1-256 bytes in the binary editor without publishing them until save.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.BinaryUndoAsync), "binary_undo", "Undo the last binary editor change.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.BinaryRedoAsync), "binary_redo", "Redo the last undone binary editor change.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.BinarySaveAsync), "binary_save", "Atomically save binary editor changes to the original file or a new path.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.BinaryCloseAsync), "binary_close", "Close a visible binary editor and discard unsaved changes after explicit MCP selection.", destructive: true, idempotent: true);
            }
            if (_settings.AllowCameraTools)
            {
                Add(tools, nameof(McpAutomationTools.CameraOpenAsync), "camera_open", "Open a visible camera debug tab over serial, TCP or UDP and connect it.");
                Add(tools, nameof(McpAutomationTools.CameraStatusAsync), "camera_status", "Read camera frame, error and byte counters plus detected formats.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.CameraCaptureAsync), "camera_capture", "Capture the latest decoded camera frame as PNG.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.CameraRegisterReadAsync), "camera_register_read", "Read one camera register through the debug protocol.");
                Add(tools, nameof(McpAutomationTools.CameraRegisterWriteAsync), "camera_register_write", "Write one camera register through the debug protocol.", destructive: true, idempotent: true);
                Add(tools, nameof(McpAutomationTools.CameraCloseAsync), "camera_close", "Close an MCP camera debug tab.", destructive: true, idempotent: true);
            }
            if (_settings.AllowNetworkDiscovery)
            {
                Add(tools, nameof(McpAutomationTools.NetworkRangesAsync), "net_list_local_ranges", "List active local IPv4 ranges available for LAN discovery.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.NetworkDiscoverAsync), "net_discover_local", "Scan one local IPv4 subnet for online and ARP-visible devices.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.NatDetectAsync), "net_detect_nat", "Probe STUN servers and classify each public NAT exit.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.UpnpDiscoverAsync), "net_discover_upnp", "Send one bounded SSDP/UPnP discovery request.", readOnly: true);
            }
            if (_settings.AllowSystemInfo)
                Add(tools, nameof(McpAutomationTools.SystemInfoAsync), "system_info", "Return local CPU, memory, OS, adapters, disks and serial ports.", readOnly: true);
            if (_settings.AllowActiveProbes)
            {
                Add(tools, nameof(McpAutomationTools.ProbePingAsync), "probe_ping", "Run an ICMP or TCP probe. This can generate network traffic.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.ProbeTcpPortsAsync), "probe_tcp_ports", "Check up to 1024 TCP ports and return open endpoints. This can generate network traffic.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.ProbeTraceAsync), "probe_trace", "Run a bounded route trace. This can generate network traffic.", readOnly: true);
                Add(tools, nameof(McpAutomationTools.ProbeDnsAsync), "probe_dns", "Run a DNS, DoH or TCP DNS query. This can generate network traffic.");
                Add(tools, nameof(McpAutomationTools.ProbeTlsAsync), "probe_tls", "Inspect a TLS endpoint certificate. This can generate network traffic.", readOnly: true);
            }
        }

        return tools;
    }

    private void Add(McpServerPrimitiveCollection<McpServerTool> tools, string methodName, string toolName, string description, bool readOnly = false, bool destructive = false, bool idempotent = false)
    {
        var method = typeof(McpAutomationTools).GetMethod(methodName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
            ?? throw new InvalidOperationException($"MCP tool method not found: {methodName}");
        tools.Add(McpServerTool.Create(method, new McpAutomationTools(_host), new McpServerToolCreateOptions
        {
            Name = toolName,
            Description = description,
            Title = DescriptionFor(toolName),
            ReadOnly = readOnly,
            Destructive = readOnly ? false : destructive ? true : null,
            Idempotent = idempotent || toolName is "serial_read" or "transport_read" or "terminal_read" or "app_status" or "session_list" or "device_status" or "device_virtual_serial_pairs" or "s3_profiles" or "s3_list_buckets" or "s3_list_objects" or "s3_task_status" or "download_list" or "pid_snapshot" or "camera_status" or "camera_capture" or "app_logs_read" or "remote_profiles" or "ssh_keys" or "stcp_tunnels" or "hosts_profiles" or "hosts_backups" or "network_presets" or "serial_bridge_presets" or "debug_presets" or "recording_sources" or "recording_status" or "recording_inspect" or "binary_status" or "binary_read" or "binary_search" or "tls_inspect_certificate",
            OpenWorld = toolName is "probe_ping" or "probe_tcp_ports" or "probe_trace" or "probe_dns" or "probe_tls" or "transport_open" or "iperf3_run" or "net_discover_local" or "net_detect_nat" or "net_discover_upnp" or "device_start" or "device_approve" or "device_disconnect" or "s3_profiles" or "s3_list_buckets" or "s3_list_objects" or "s3_download_start" or "s3_upload_start" or "s3_delete" or "download_add" or "pid_open" or "camera_open" or "camera_register_read" or "camera_register_write",
            UseStructuredContent = true
        }));
    }

    private static string DescriptionFor(string toolName) => toolName switch
    {
        "app_status" => "EmbedDesk 状态",
        "session_list" => "会话列表",
        "serial_list_ports" => "串口列表",
        "serial_open" => "打开串口",
        "serial_read" => "读取串口",
        "serial_write" => "写入串口",
        "serial_set_control_lines" => "设置串口控制线",
        "serial_close" => "关闭串口",
        "transport_open" => "打开网络会话",
        "transport_read" => "读取网络会话",
        "transport_write" => "写入网络会话",
        "transport_close" => "关闭网络会话",
        "mqtt_open" => "打开 MQTT 会话",
        "mqtt_subscriptions" => "MQTT 订阅列表",
        "mqtt_subscribe" => "添加 MQTT 订阅",
        "mqtt_unsubscribe" => "移除 MQTT 订阅",
        "mqtt_publish" => "发布 MQTT 消息",
        "device_status" => "连接中心状态",
        "device_start" => "连接中心上线",
        "device_stop" => "连接中心下线",
        "device_approve" => "设备连接授权",
        "device_disconnect" => "断开设备连接",
        "device_service_set" => "设置共享服务",
        "device_service_delete" => "删除共享服务",
        "device_virtual_serial_pairs" => "虚拟串口对列表",
        "terminal_profiles" => "终端配置列表",
        "app_logs_read" => "运行日志读取",
        "app_logs_clear" => "清理运行日志",
        "remote_profiles" => "远程连接配置列表",
        "remote_profile_save" => "保存远程连接配置",
        "remote_profile_delete" => "删除远程连接配置",
        "remote_profile_credential_prompt" => "输入远程连接凭据",
        "ssh_keys" => "SSH 密钥列表",
        "ssh_key_add" => "登记 SSH 私钥",
        "ssh_key_remove" => "移除 SSH 私钥",
        "stcp_tunnels" => "STCP 配置列表",
        "stcp_tunnel_save" => "保存 STCP 配置",
        "stcp_tunnel_delete" => "删除 STCP 配置",
        "configuration_export" => "导出配置",
        "configuration_import" => "导入配置",
        "hosts_profiles" => "Hosts 方案列表",
        "hosts_profile_save" => "保存 Hosts 方案",
        "hosts_profile_delete" => "删除 Hosts 方案",
        "hosts_export" => "导出 Hosts 方案",
        "hosts_import" => "导入 Hosts 方案",
        "hosts_backups" => "Hosts 备份列表",
        "hosts_restore_backup" => "恢复 Hosts 备份",
        "network_presets" => "网络连接预设列表",
        "network_preset_save" => "保存网络连接预设",
        "network_preset_delete" => "删除网络连接预设",
        "serial_bridge_presets" => "网络串口预设列表",
        "serial_bridge_preset_save" => "保存网络串口预设",
        "serial_bridge_preset_delete" => "删除网络串口预设",
        "debug_presets" => "调试连接预设列表",
        "debug_preset_save" => "保存调试连接预设",
        "debug_preset_delete" => "删除调试连接预设",
        "recording_sources" => "录制来源列表",
        "recording_start" => "开始流量录制",
        "recording_stop" => "停止流量录制",
        "recording_status" => "录制任务状态",
        "recording_inspect" => "检查流量录制",
        "recording_export_source" => "导出会话历史",
        "recording_replay" => "回放流量录制",
        "recording_cancel" => "取消录制任务",
        "binary_open" => "打开二进制编辑器",
        "binary_status" => "二进制编辑状态",
        "binary_read" => "读取二进制文件",
        "binary_search" => "搜索二进制文件",
        "binary_replace" => "覆盖二进制字节",
        "binary_undo" => "撤销二进制修改",
        "binary_redo" => "重做二进制修改",
        "binary_save" => "保存二进制文件",
        "binary_close" => "关闭二进制编辑器",
        "tls_generate_key" => "生成 TLS 密钥",
        "tls_generate_csr" => "生成 TLS CSR",
        "tls_generate_certificate" => "生成自签名证书",
        "tls_issue_certificate" => "签发 TLS 证书",
        "tls_inspect_certificate" => "解析 TLS 证书",
        "tls_import_pkcs12" => "导入 PKCS#12",
        "tls_export_pkcs12" => "导出 PKCS#12",
        "terminal_open" => "打开终端",
        "terminal_read" => "读取终端",
        "terminal_write" => "写入终端",
        "terminal_resize" => "调整终端尺寸",
        "terminal_close" => "关闭终端",
        "remote_exec" => "远程执行命令",
        "remote_fs_list" => "远程列目录",
        "remote_fs_read_text" => "读取远程文本",
        "remote_fs_write_text" => "写入远程文本",
        "remote_fs_mkdir" => "创建远程目录",
        "remote_fs_upload_start" => "开始 SSH 文件上传",
        "remote_fs_download_start" => "开始 SSH 文件下载",
        "remote_fs_task_status" => "SSH 文件任务状态",
        "remote_fs_task_cancel" => "取消 SSH 文件任务",
        "probe_ping" => "网络探测",
        "probe_tcp_ports" => "TCP 端口探测",
        "probe_trace" => "路由追踪",
        "probe_dns" => "DNS 查询",
        "probe_tls" => "TLS 检查",
        "serial_force_open" => "强制释放并打开串口",
        "mapping_list" => "映射规则列表",
        "mapping_set" => "设置映射规则",
        "mapping_delete" => "删除映射规则",
        "hosts_status" => "Hosts 管理区块",
        "hosts_apply" => "应用 Hosts 规则",
        "hosts_remove" => "移除 Hosts 规则",
        "remote_fs_delete" => "删除远程路径",
        "remote_fs_rename" => "重命名远程路径",
        "media_list" => "可移动磁盘列表",
        "media_write_image" => "写入可移动磁盘",
        "media_format_fat32" => "格式化可移动磁盘",
        "desktop_profiles" => "VNC 配置列表",
        "desktop_open" => "打开 VNC 桌面",
        "desktop_close" => "关闭 VNC 桌面",
        "desktop_screenshot" => "截取 VNC 桌面",
        "desktop_pointer" => "VNC 鼠标操作",
        "desktop_click" => "VNC 点击",
        "desktop_key" => "VNC 键盘操作",
        "desktop_hotkey" => "VNC 组合键",
        "desktop_text" => "VNC 文本输入",
        "iperf3_run" => "iperf3 测速",
        "iperf3_server_start" => "启动 iperf3 服务端",
        "iperf3_server_status" => "iperf3 服务端状态",
        "iperf3_server_stop" => "停止 iperf3 服务端",
        "net_list_local_ranges" => "本机网段列表",
        "net_discover_local" => "内网设备发现",
        "net_detect_nat" => "NAT 类型检测",
        "net_discover_upnp" => "UPnP 发现",
        "system_info" => "本机系统信息",
        "s3_profiles" => "S3 配置列表",
        "s3_list_buckets" => "S3 存储桶列表",
        "s3_list_objects" => "S3 对象列表",
        "s3_download_start" => "开始 S3 下载",
        "s3_upload_start" => "开始 S3 上传",
        "s3_task_status" => "S3 传输状态",
        "s3_task_cancel" => "取消 S3 传输",
        "s3_delete" => "删除 S3 对象",
        "download_add" => "添加下载任务",
        "download_list" => "下载任务列表",
        "download_pause" => "暂停下载",
        "download_resume" => "继续下载",
        "download_cancel" => "取消下载",
        "download_clear_finished" => "清理已结束下载",
        "lan_files_start_server" => "启动局域网文件服务",
        "lan_files_stop_server" => "停止局域网文件服务",
        "lan_files_status" => "局域网文件服务状态",
        "lan_files_discover" => "发现局域网文件服务",
        "lan_files_list" => "局域网文件列表",
        "lan_files_upload_start" => "开始局域网文件上传",
        "lan_files_download_start" => "开始局域网文件下载",
        "lan_files_task_status" => "局域网文件任务状态",
        "lan_files_task_cancel" => "取消局域网文件任务",
        "pid_open" => "打开 PID 调试",
        "pid_snapshot" => "PID 结构化采样",
        "pid_set_parameters" => "设置 PID 参数",
        "pid_set_target" => "设置 PID 目标",
        "pid_set_period" => "设置 PID 周期",
        "pid_control" => "控制 PID",
        "pid_clear_samples" => "清空 PID 采样",
        "pid_export_csv" => "导出 PID CSV",
        "pid_close" => "关闭 PID 调试",
        "camera_open" => "打开摄像头调试",
        "camera_status" => "摄像头状态",
        "camera_capture" => "截取摄像头画面",
        "camera_register_read" => "读取摄像头寄存器",
        "camera_register_write" => "写入摄像头寄存器",
        "camera_close" => "关闭摄像头调试",
        _ => toolName
    };
}

/// <summary>Adapter methods are intentionally one call per operation; each method gets a generated JSON schema.</summary>
public sealed class McpAutomationTools(IMcpAutomationHost mcpHost)
{
    [Description("Return EmbedDesk MCP status.")]
    public Task<McpAppStatus> AppStatusAsync(CancellationToken cancellationToken = default) => mcpHost.GetStatusAsync(cancellationToken);

    [Description("List live sessions.")]
    public Task<IReadOnlyList<McpSessionInfo>> SessionListAsync(CancellationToken cancellationToken = default) => mcpHost.ListSessionsAsync(cancellationToken);

    [Description("Return connection-center status.")]
    public Task<McpDeviceStatus> DeviceStatusAsync(CancellationToken cancellationToken = default) => mcpHost.GetDeviceStatusAsync(cancellationToken);
    [Description("Bring the connection center online.")]
    public Task<McpDeviceActionResult> DeviceStartAsync(CancellationToken cancellationToken = default) =>
        mcpHost.StartDeviceAsync(cancellationToken);

    [Description("Take the connection center offline.")]
    public Task<McpDeviceActionResult> DeviceStopAsync(CancellationToken cancellationToken = default) =>
        mcpHost.StopDeviceAsync(cancellationToken);

    [Description("Approve or reject one pending device authorization.")]
    public Task<McpDeviceActionResult> DeviceApproveAsync(string session_id, bool allow,
        CancellationToken cancellationToken = default) =>
        mcpHost.ApproveDeviceAsync(session_id, allow, cancellationToken);

    [Description("Disconnect one active device peer.")]
    public Task<McpDeviceActionResult> DeviceDisconnectAsync(string session_id,
        CancellationToken cancellationToken = default) =>
        mcpHost.DisconnectDevicePeerAsync(session_id, cancellationToken);

    [Description("Create or update one local shared service.")]
    public Task<McpDeviceService> DeviceServiceSetAsync(string name, string kind, string? service_id = null,
        string target_host = "127.0.0.1", int target_port = 0, string port_name = "", bool enabled = true,
        CancellationToken cancellationToken = default) =>
        mcpHost.SaveDeviceServiceAsync(service_id, name, kind, target_host, target_port, port_name, enabled, cancellationToken);

    [Description("Delete one local shared service.")]
    public Task<McpDeviceService> DeviceServiceDeleteAsync(string service_id, CancellationToken cancellationToken = default) =>
        mcpHost.DeleteDeviceServiceAsync(service_id, cancellationToken);

    [Description("List com0com serial pairs for remote serial mappings.")]
    public Task<IReadOnlyList<McpVirtualSerialPair>> DeviceVirtualSerialPairsAsync(
        CancellationToken cancellationToken = default) => mcpHost.ListVirtualSerialPairsAsync(cancellationToken);

    [Description("List serial ports.")]
    public Task<IReadOnlyList<McpSerialPortInfo>> SerialListPortsAsync(CancellationToken cancellationToken = default) => mcpHost.ListSerialPortsAsync(cancellationToken);

    [Description("Open a serial port.")]
    public Task<McpSessionInfo> SerialOpenAsync(string port_name, int baud_rate = 115200, int data_bits = 8,
        string parity = "none", string stop_bits = "one", string flow_control = "none", bool dtr = false, bool rts = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.OpenSerialAsync(port_name, baud_rate, data_bits, parity, stop_bits, flow_control, dtr, rts, cancellationToken);

    [Description("Read serial data using a sequence cursor.")]
    public Task<McpReadPage> SerialReadAsync(string session_id, long after_sequence = 0, int max_bytes = 65536,
        int wait_ms = 0, CancellationToken cancellationToken = default) =>
        mcpHost.ReadSerialAsync(session_id, after_sequence, max_bytes, wait_ms, cancellationToken);

    [Description("Write serial data. request_id makes retries safe.")]
    public Task<McpWriteResult> SerialWriteAsync(string session_id, string data, string encoding = "utf8",
        bool append_crlf = false, string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.WriteSerialAsync(session_id, data, encoding, append_crlf, request_id, cancellationToken);

    [Description("Set DTR and RTS.")]
    public Task SerialSetControlLinesAsync(string session_id, bool dtr, bool rts, CancellationToken cancellationToken = default) =>
        mcpHost.SetSerialControlLinesAsync(session_id, dtr, rts, cancellationToken);

    [Description("Close a serial session.")]
    public Task SerialCloseAsync(string session_id, CancellationToken cancellationToken = default) => mcpHost.CloseSerialAsync(session_id, cancellationToken);

    [Description("Open a transport session.")]
    public Task<McpSessionInfo> TransportOpenAsync(string protocol = "tcp", string mode = "client", string local_host = "127.0.0.1",
        int local_port = 0, string remote_host = "127.0.0.1", int remote_port = 9000, bool auto_reconnect = true,
        bool lock_first_udp_peer = false, CancellationToken cancellationToken = default) =>
        mcpHost.OpenTransportAsync(protocol, mode, local_host, local_port, remote_host, remote_port, auto_reconnect, lock_first_udp_peer, cancellationToken);

    [Description("Read transport data using a sequence cursor.")]
    public Task<McpReadPage> TransportReadAsync(string session_id, long after_sequence = 0, int max_bytes = 65536,
        int wait_ms = 0, CancellationToken cancellationToken = default) =>
        mcpHost.ReadTransportAsync(session_id, after_sequence, max_bytes, wait_ms, cancellationToken);

    [Description("Write transport data.")]
    public Task<McpWriteResult> TransportWriteAsync(string session_id, string data, string encoding = "utf8",
        string? remote_endpoint = null, string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.WriteTransportAsync(session_id, data, encoding, remote_endpoint, request_id, cancellationToken);

    [Description("Close a transport session.")]
    public Task TransportCloseAsync(string session_id, CancellationToken cancellationToken = default) => mcpHost.CloseTransportAsync(session_id, cancellationToken);
    [Description("Open a full MQTT client session.")]
    public Task<McpSessionInfo> MqttOpenAsync(string host = "127.0.0.1", int port = 1883,
        string client_id = "", string username = "", string password = "", bool use_tls = false,
        string ca_certificate_path = "", string client_certificate_path = "", string client_certificate_password = "",
        IReadOnlyList<McpMqttSubscription>? subscriptions = null, string publish_topic = "", int quality_of_service = 0,
        bool retain = false, bool clean_session = true, int keep_alive_seconds = 60, int protocol_version = 4,
        string will_topic = "", string will_payload = "", int will_quality_of_service = 0, bool will_retain = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.OpenMqttAsync(host, port, client_id, username, password, use_tls, ca_certificate_path,
            client_certificate_path, client_certificate_password,
            subscriptions ?? [new McpMqttSubscription("embeddesk", quality_of_service)], publish_topic,
            quality_of_service, retain, clean_session, keep_alive_seconds, protocol_version, will_topic,
            will_payload, will_quality_of_service, will_retain, cancellationToken);

    [Description("List MQTT subscriptions.")]
    public Task<IReadOnlyList<McpMqttSubscription>> MqttSubscriptionsAsync(string session_id,
        CancellationToken cancellationToken = default) => mcpHost.ListMqttSubscriptionsAsync(session_id, cancellationToken);

    [Description("Add or update MQTT subscriptions.")]
    public Task<IReadOnlyList<McpMqttSubscription>> MqttSubscribeAsync(string session_id,
        IReadOnlyList<McpMqttSubscription> subscriptions, CancellationToken cancellationToken = default) =>
        mcpHost.SubscribeMqttAsync(session_id, subscriptions, cancellationToken);

    [Description("Remove MQTT subscriptions.")]
    public Task<IReadOnlyList<McpMqttSubscription>> MqttUnsubscribeAsync(string session_id,
        IReadOnlyList<string> topics, CancellationToken cancellationToken = default) =>
        mcpHost.UnsubscribeMqttAsync(session_id, topics, cancellationToken);

    [Description("Publish one MQTT message.")]
    public Task<McpMqttPublishResult> MqttPublishAsync(string session_id, string topic, string data,
        string encoding = "utf8", int quality_of_service = 0, bool retain = false, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.PublishMqttAsync(session_id, topic, data, encoding, quality_of_service, retain, request_id, cancellationToken);

    [Description("List saved SSH and Telnet profiles without credentials.")]
    public Task<IReadOnlyList<McpTerminalProfile>> TerminalProfilesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListTerminalProfilesAsync(cancellationToken);

    [Description("Read bounded application logs after a sequence cursor.")]
    public Task<McpLogPage> AppLogsReadAsync(long after_sequence = 0, int limit = 200, string? category = null,
        string? kind = null, string? search = null, CancellationToken cancellationToken = default) =>
        mcpHost.ReadLogsAsync(after_sequence, limit, category, kind, search, cancellationToken);

    [Description("Clear the in-memory application log window.")]
    public Task<McpLogClearResult> AppLogsClearAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ClearLogsAsync(cancellationToken);

    [Description("List saved remote connection profiles without secrets.")]
    public Task<IReadOnlyList<McpRemoteProfile>> RemoteProfilesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListRemoteProfilesAsync(cancellationToken);

    [Description("Create or update one non-secret remote connection profile.")]
    public Task<McpRemoteProfile> RemoteProfileSaveAsync(string name, string protocol, string host = "", int port = 0,
        string username = "", bool accept_unknown_host_key = false, string authentication_mode = "password",
        string private_key_path = "", string s3_region = "us-east-1", string s3_bucket = "",
        string? existing_name = null, CancellationToken cancellationToken = default) =>
        mcpHost.SaveRemoteProfileAsync(name, protocol, host, port, username, accept_unknown_host_key,
            authentication_mode, private_key_path, s3_region, s3_bucket, existing_name, cancellationToken);

    [Description("Delete one saved remote connection profile.")]
    public Task<McpRemoteProfile> RemoteProfileDeleteAsync(string name, CancellationToken cancellationToken = default) =>
        mcpHost.DeleteRemoteProfileAsync(name, cancellationToken);

    [Description("Prompt the local user for one remote credential without passing the secret through MCP.")]
    public Task<McpCredentialPromptResult> RemoteCredentialPromptAsync(string name,
        string credential_kind = "auto", CancellationToken cancellationToken = default) =>
        mcpHost.PromptRemoteCredentialAsync(name, credential_kind, cancellationToken);

    [Description("List registered SSH private-key paths.")]
    public Task<IReadOnlyList<string>> SshKeysAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListSshKeysAsync(cancellationToken);

    [Description("Register an existing local private-key file path.")]
    public Task<McpSshKeyChange> SshKeyAddAsync(string path, CancellationToken cancellationToken = default) =>
        mcpHost.AddSshKeyAsync(path, cancellationToken);

    [Description("Remove one registered SSH private-key path without deleting the file.")]
    public Task<McpSshKeyChange> SshKeyRemoveAsync(string path, CancellationToken cancellationToken = default) =>
        mcpHost.RemoveSshKeyAsync(path, cancellationToken);

    [Description("List saved STCP profiles without shared secrets.")]
    public Task<IReadOnlyList<McpStcpTunnel>> StcpTunnelsAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListStcpTunnelsAsync(cancellationToken);

    [Description("Create or update one STCP profile.")]
    public Task<McpStcpTunnelSaveResult> StcpTunnelSaveAsync(string name, string role, string server_address,
        int server_port = 7000, string service_name = "default", string target_host = "127.0.0.1",
        int target_port = 22, int local_port = 0, int max_bytes_per_second = 0, bool enabled = true,
        string? profile_id = null, string? secret = null, CancellationToken cancellationToken = default) =>
        mcpHost.SaveStcpTunnelAsync(profile_id, name, role, server_address, server_port, service_name, target_host,
            target_port, local_port, max_bytes_per_second, enabled, secret, cancellationToken);

    [Description("Delete one saved STCP profile and its shared secret.")]
    public Task<McpStcpTunnel> StcpTunnelDeleteAsync(string profile_id, CancellationToken cancellationToken = default) =>
        mcpHost.DeleteStcpTunnelAsync(profile_id, cancellationToken);

    [Description("Export non-secret configuration to an atomic JSON file.")]
    public Task<McpConfigurationExportResult> ConfigurationExportAsync(string path, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.ExportConfigurationAsync(path, overwrite, cancellationToken);

    [Description("Import and merge a non-secret configuration JSON file.")]
    public Task<McpConfigurationImportResult> ConfigurationImportAsync(string path,
        CancellationToken cancellationToken = default) =>
        mcpHost.ImportConfigurationAsync(path, cancellationToken);

    [Description("List local Hosts draft profiles.")]
    public Task<McpHostsProfiles> HostsProfilesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListHostsProfilesAsync(cancellationToken);

    [Description("Create or replace one local Hosts draft profile.")]
    public Task<McpHostsProfiles> HostsProfileSaveAsync(string name, IReadOnlyList<McpHostsRule> rules,
        bool select = true, CancellationToken cancellationToken = default) =>
        mcpHost.SaveHostsProfileAsync(name, rules, select, cancellationToken);

    [Description("Delete one local Hosts draft profile.")]
    public Task<McpHostsProfiles> HostsProfileDeleteAsync(string name,
        CancellationToken cancellationToken = default) =>
        mcpHost.DeleteHostsProfileAsync(name, cancellationToken);

    [Description("Export local Hosts draft profiles.")]
    public Task<McpHostsConfigurationResult> HostsExportAsync(string path, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.ExportHostsProfilesAsync(path, overwrite, cancellationToken);

    [Description("Import local Hosts draft profiles.")]
    public Task<McpHostsConfigurationResult> HostsImportAsync(string path,
        CancellationToken cancellationToken = default) =>
        mcpHost.ImportHostsProfilesAsync(path, cancellationToken);

    [Description("List Hosts backups created by EmbedDesk.")]
    public Task<IReadOnlyList<McpHostsBackup>> HostsBackupsAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListHostsBackupsAsync(cancellationToken);

    [Description("Restore one Hosts backup after creating a safety backup.")]
    public Task<McpHostsRestoreResult> HostsRestoreAsync(string path,
        CancellationToken cancellationToken = default) =>
        mcpHost.RestoreHostsBackupAsync(path, cancellationToken);

    [Description("List saved network connection presets.")]
    public Task<IReadOnlyList<McpNetworkPreset>> NetworkPresetsAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListNetworkPresetsAsync(cancellationToken);

    [Description("Create or update one network connection preset.")]
    public Task<McpNetworkPreset> NetworkPresetSaveAsync(string name, string protocol, string mode,
        string local_host = "0.0.0.0", int local_port = 9000, string client_local_address = "",
        string remote_host = "127.0.0.1", int remote_port = 9000, bool auto_reconnect = false,
        bool treat_as_http = false, string mqtt_topic = "embeddesk", string mqtt_username = "",
        bool mqtt_use_tls = false, string? preset_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.SaveNetworkPresetAsync(preset_id, name, protocol, mode, local_host, local_port,
            client_local_address, remote_host, remote_port, auto_reconnect, treat_as_http, mqtt_topic,
            mqtt_username, mqtt_use_tls, cancellationToken);

    [Description("Delete one saved network connection preset.")]
    public Task<McpNetworkPreset> NetworkPresetDeleteAsync(string preset_id,
        CancellationToken cancellationToken = default) =>
        mcpHost.DeleteNetworkPresetAsync(preset_id, cancellationToken);

    [Description("List saved network serial bridge presets.")]
    public Task<IReadOnlyList<McpSerialBridgePreset>> SerialBridgePresetsAsync(
        CancellationToken cancellationToken = default) =>
        mcpHost.ListSerialBridgePresetsAsync(cancellationToken);

    [Description("Create or update one network serial bridge preset.")]
    public Task<McpSerialBridgePreset> SerialBridgePresetSaveAsync(string name, string host, int port = 9100,
        string? preset_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.SaveSerialBridgePresetAsync(preset_id, name, host, port, cancellationToken);

    [Description("Delete one network serial bridge preset.")]
    public Task<McpSerialBridgePreset> SerialBridgePresetDeleteAsync(string preset_id,
        CancellationToken cancellationToken = default) =>
        mcpHost.DeleteSerialBridgePresetAsync(preset_id, cancellationToken);

    [Description("List saved debug assistant presets.")]
    public Task<IReadOnlyList<McpDebugPreset>> DebugPresetsAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListDebugPresetsAsync(cancellationToken);

    [Description("Create or update one debug assistant preset.")]
    public Task<McpDebugPreset> DebugPresetSaveAsync(string name, string transport = "serial",
        string host = "127.0.0.1", int port = 9000, string port_name = "", int baud_rate = 115200,
        int data_bits = 8, string parity = "none", string stop_bits = "one", string flow_control = "none",
        string local_host = "0.0.0.0", int local_port = 0, int timeout_milliseconds = 10000,
        string? preset_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.SaveDebugPresetAsync(preset_id, name, transport, host, port, port_name, baud_rate, data_bits,
            parity, stop_bits, flow_control, local_host, local_port, timeout_milliseconds, cancellationToken);

    [Description("Delete one saved debug assistant preset.")]
    public Task<McpDebugPreset> DebugPresetDeleteAsync(string preset_id,
        CancellationToken cancellationToken = default) =>
        mcpHost.DeleteDebugPresetAsync(preset_id, cancellationToken);

    [Description("List live sessions available for traffic recording.")]
    public Task<IReadOnlyList<McpRecordingSource>> RecordingSourcesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListRecordingSourcesAsync(cancellationToken);

    [Description("Start recording one live session to .edbgtrace.")]
    public Task<McpRecordingTask> RecordingStartAsync(string session_id, string path, bool overwrite = false,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.StartRecordingAsync(session_id, path, overwrite, request_id, cancellationToken);

    [Description("Stop a recording task and finalize its file.")]
    public Task<McpRecordingTask> RecordingStopAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.StopRecordingAsync(task_id, cancellationToken);

    [Description("Read recording or replay task status.")]
    public Task<McpRecordingTask> RecordingStatusAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.GetRecordingStatusAsync(task_id, cancellationToken);

    [Description("Inspect a .edbgtrace file without replaying it.")]
    public Task<McpRecordingInfo> RecordingInspectAsync(string path, CancellationToken cancellationToken = default) =>
        mcpHost.InspectRecordingAsync(path, cancellationToken);

    [Description("Export one live session history to .edbgtrace.")]
    public Task<McpRecordingTask> RecordingExportAsync(string session_id, string path, bool overwrite = false,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.ExportRecordingSourceAsync(session_id, path, overwrite, request_id, cancellationToken);

    [Description("Replay a .edbgtrace file, optionally resending TX to a serial session.")]
    public Task<McpRecordingTask> RecordingReplayAsync(string path, string? target_session_id = null,
        double speed = 1, string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.ReplayRecordingAsync(path, target_session_id, speed, request_id, cancellationToken);

    [Description("Cancel a recording or replay task.")]
    public Task<McpRecordingTask> RecordingCancelAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.CancelRecordingTaskAsync(task_id, cancellationToken);

    [Description("Open a file in the visible binary editor.")]
    public Task<McpBinarySessionInfo> BinaryOpenAsync(string path, CancellationToken cancellationToken = default) =>
        mcpHost.OpenBinaryFileAsync(path, cancellationToken);

    [Description("Read binary editor status.")]
    public Task<McpBinarySessionInfo> BinaryStatusAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.GetBinaryStatusAsync(session_id, cancellationToken);

    [Description("Read a bounded byte range from the binary editor.")]
    public Task<McpBinaryReadResult> BinaryReadAsync(string session_id, long offset, int length = 4096,
        CancellationToken cancellationToken = default) =>
        mcpHost.ReadBinaryAsync(session_id, offset, length, cancellationToken);

    [Description("Search bytes in the binary editor.")]
    public Task<McpBinarySearchResult> BinarySearchAsync(string session_id, string pattern,
        string encoding = "hex", long start = 0, CancellationToken cancellationToken = default) =>
        mcpHost.SearchBinaryAsync(session_id, pattern, encoding, start, cancellationToken);

    [Description("Overwrite 1-256 bytes in the binary editor without saving.")]
    public Task<McpBinarySessionInfo> BinaryReplaceAsync(string session_id, long offset, string data,
        string encoding = "hex", CancellationToken cancellationToken = default) =>
        mcpHost.ReplaceBinaryAsync(session_id, offset, data, encoding, cancellationToken);

    [Description("Undo the last binary editor change.")]
    public Task<McpBinarySessionInfo> BinaryUndoAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.UndoBinaryAsync(session_id, cancellationToken);

    [Description("Redo the last undone binary editor change.")]
    public Task<McpBinarySessionInfo> BinaryRedoAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.RedoBinaryAsync(session_id, cancellationToken);

    [Description("Atomically save binary editor changes.")]
    public Task<McpBinaryMutationResult> BinarySaveAsync(string session_id, string? path = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.SaveBinaryAsync(session_id, path, cancellationToken);

    [Description("Close the binary editor session.")]
    public Task BinaryCloseAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.CloseBinaryAsync(session_id, cancellationToken);

    [Description("Generate a private/public key pair into files.")]
    public Task<McpTlsArtifactResult> TlsGenerateKeyAsync(string algorithm, string private_key_path,
        string public_key_path, bool overwrite = false, CancellationToken cancellationToken = default) =>
        mcpHost.GenerateTlsKeyAsync(algorithm, private_key_path, public_key_path, overwrite, cancellationToken);

    [Description("Generate a key pair and certificate signing request into files.")]
    public Task<McpTlsArtifactResult> TlsGenerateCsrAsync(string algorithm, string subject,
        IReadOnlyList<string> subject_alternative_names, string csr_path, string private_key_path,
        string public_key_path, bool overwrite = false, CancellationToken cancellationToken = default) =>
        mcpHost.GenerateTlsCsrAsync(algorithm, subject, subject_alternative_names, csr_path,
            private_key_path, public_key_path, overwrite, cancellationToken);

    [Description("Generate a self-signed certificate and key files.")]
    public Task<McpTlsArtifactResult> TlsGenerateCertificateAsync(string algorithm, string subject,
        IReadOnlyList<string> subject_alternative_names, int valid_days, string certificate_path,
        string private_key_path, string public_key_path, bool certificate_authority = false,
        bool server_authentication = true, bool client_authentication = true, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.GenerateTlsCertificateAsync(algorithm, subject, subject_alternative_names, valid_days,
            certificate_authority, server_authentication, client_authentication, certificate_path,
            private_key_path, public_key_path, overwrite, cancellationToken);

    [Description("Issue an end-entity certificate from a CSR and local CA files.")]
    public Task<McpTlsArtifactResult> TlsIssueCertificateAsync(string csr_path, string ca_certificate_path,
        string ca_private_key_path, int valid_days, string output_path, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.IssueTlsCertificateAsync(csr_path, ca_certificate_path, ca_private_key_path,
            valid_days, output_path, overwrite, cancellationToken);

    [Description("Inspect a local certificate.")]
    public Task<McpTlsCertificateInfo> TlsInspectCertificateAsync(string path,
        CancellationToken cancellationToken = default) =>
        mcpHost.InspectTlsCertificateAsync(path, cancellationToken);

    [Description("Import PKCS#12 into separate certificate and key files.")]
    public Task<McpTlsArtifactResult> TlsImportPkcs12Async(string path, string password,
        string certificate_path, string private_key_path, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.ImportTlsPkcs12Async(path, password, certificate_path, private_key_path, overwrite, cancellationToken);

    [Description("Export a certificate and private key to PKCS#12.")]
    public Task<McpTlsArtifactResult> TlsExportPkcs12Async(string certificate_path, string private_key_path,
        string output_path, string? password = null, bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.ExportTlsPkcs12Async(certificate_path, private_key_path, password, output_path, overwrite, cancellationToken);

    [Description("Open a configured SSH or Telnet profile.")]
    public Task<McpSessionInfo> TerminalOpenAsync(string profile_name, CancellationToken cancellationToken = default) =>
        mcpHost.OpenTerminalAsync(profile_name, cancellationToken);

    [Description("Read terminal data using a sequence cursor.")]
    public Task<McpReadPage> TerminalReadAsync(string session_id, long after_sequence = 0, int max_bytes = 65536,
        int wait_ms = 0, CancellationToken cancellationToken = default) =>
        mcpHost.ReadTerminalAsync(session_id, after_sequence, max_bytes, wait_ms, cancellationToken);

    [Description("Write terminal data.")]
    public Task<McpWriteResult> TerminalWriteAsync(string session_id, string text, bool append_new_line = false,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.WriteTerminalAsync(session_id, text, append_new_line, request_id, cancellationToken);

    [Description("Resize a terminal PTY.")]
    public Task TerminalResizeAsync(string session_id, int columns, int rows, CancellationToken cancellationToken = default) =>
        mcpHost.ResizeTerminalAsync(session_id, columns, rows, cancellationToken);

    [Description("Close a terminal session.")]
    public Task TerminalCloseAsync(string session_id, CancellationToken cancellationToken = default) => mcpHost.CloseTerminalAsync(session_id, cancellationToken);

    [Description("Execute one non-interactive SSH command.")]
    public Task<McpRemoteCommandResult> RemoteExecAsync(string session_id, string command, int timeout_ms = 30000,
        int max_output_bytes = 1048576, CancellationToken cancellationToken = default) =>
        mcpHost.ExecuteRemoteCommandAsync(session_id, command, timeout_ms, max_output_bytes, cancellationToken);

    [Description("List a remote directory.")]
    public Task<IReadOnlyList<McpRemoteFileEntry>> RemoteFilesListAsync(string session_id, string path,
        CancellationToken cancellationToken = default) => mcpHost.ListRemoteFilesAsync(session_id, path, cancellationToken);

    [Description("Read a bounded remote UTF-8 text file.")]
    public Task<McpRemoteTextFile> RemoteFileReadTextAsync(string session_id, string path, int max_bytes = 1048576,
        CancellationToken cancellationToken = default) => mcpHost.ReadRemoteTextFileAsync(session_id, path, max_bytes, cancellationToken);

    [Description("Write bounded UTF-8, hex or base64 data to a remote file.")]
    public Task<McpRemoteFileWriteResult> RemoteFileWriteTextAsync(string session_id, string path, string text,
        string encoding = "utf8", bool overwrite = false, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.WriteRemoteTextFileAsync(session_id, path, text, encoding, overwrite, request_id, cancellationToken);

    [Description("Create one remote directory.")]
    public Task<McpRemoteDirectoryResult> RemoteDirectoryCreateAsync(string session_id, string path,
        CancellationToken cancellationToken = default) =>
        mcpHost.CreateRemoteDirectoryAsync(session_id, path, cancellationToken);
    [Description("Start a task-managed SSH upload.")]
    public Task<McpRemoteTransferTask> RemoteFileUploadStartAsync(string session_id, string local_path,
        string remote_path, bool overwrite = false, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.StartRemoteFileUploadAsync(session_id, local_path, remote_path, overwrite, request_id, cancellationToken);

    [Description("Start a task-managed SSH download.")]
    public Task<McpRemoteTransferTask> RemoteFileDownloadStartAsync(string session_id, string remote_path,
        string local_path, bool overwrite = false, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.StartRemoteFileDownloadAsync(session_id, remote_path, local_path, overwrite, request_id, cancellationToken);

    [Description("Read an SSH file transfer task.")]
    public Task<McpRemoteTransferTask> RemoteFileTaskStatusAsync(string task_id,
        CancellationToken cancellationToken = default) => mcpHost.GetRemoteFileTaskStatusAsync(task_id, cancellationToken);

    [Description("Cancel an SSH file transfer task.")]
    public Task<McpRemoteTransferTask> RemoteFileTaskCancelAsync(string task_id,
        CancellationToken cancellationToken = default) => mcpHost.CancelRemoteFileTaskAsync(task_id, cancellationToken);

    [Description("Force-release foreign COM handles and open a visible serial session.")]
    public Task<McpSerialForceOpenResult> SerialForceOpenAsync(string port_name, int baud_rate = 115200, int data_bits = 8,
        string parity = "none", string stop_bits = "one", string flow_control = "none", bool dtr = false, bool rts = false,
        CancellationToken cancellationToken = default) =>
        mcpHost.ForceOpenSerialAsync(port_name, baud_rate, data_bits, parity, stop_bits, flow_control, dtr, rts, cancellationToken);

    [Description("List saved TCP/UDP mapping rules.")]
    public Task<IReadOnlyList<McpMappingRuleInfo>> MappingListAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListMappingsAsync(cancellationToken);

    [Description("Create, enable or disable one TCP, UDP or com0com serial mapping.")]
    public Task<McpMappingRuleInfo> MappingSetAsync(string device_id, string service_id, string kind,
        int local_port = 0, string virtual_port = "", string bridge_port = "", bool enabled = true,
        CancellationToken cancellationToken = default) =>
        mcpHost.SetMappingAsync(device_id, service_id, kind, local_port, virtual_port, bridge_port, enabled, cancellationToken);

    [Description("Delete one saved mapping rule.")]
    public Task MappingDeleteAsync(string rule_id, CancellationToken cancellationToken = default) =>
        mcpHost.DeleteMappingAsync(rule_id, cancellationToken);

    [Description("Read the EmbedDesk-managed Hosts block.")]
    public Task<McpHostsStatus> HostsStatusAsync(CancellationToken cancellationToken = default) =>
        mcpHost.GetHostsStatusAsync(cancellationToken);

    [Description("Replace the EmbedDesk-managed Hosts block.")]
    public Task<McpHostsApplyResult> HostsApplyAsync(IReadOnlyList<McpHostsRule> rules, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.ApplyHostsAsync(rules, request_id, cancellationToken);

    [Description("Remove the EmbedDesk-managed Hosts block.")]
    public Task<McpHostsApplyResult> HostsRemoveAsync(string? request_id = null,
        CancellationToken cancellationToken = default) => mcpHost.RemoveHostsAsync(request_id, cancellationToken);

    [Description("Delete one remote path through SFTP.")]
    public Task<McpRemotePathResult> RemoteFileDeleteAsync(string session_id, string path, bool directory = false,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.DeleteRemotePathAsync(session_id, path, directory, request_id, cancellationToken);

    [Description("Rename or move one remote path through SFTP.")]
    public Task<McpRemotePathResult> RemoteFileRenameAsync(string session_id, string source_path, string destination_path,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.RenameRemotePathAsync(session_id, source_path, destination_path, request_id, cancellationToken);

    [Description("List removable disks eligible for raw image operations.")]
    public Task<IReadOnlyList<McpMediaDisk>> MediaListAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListRemovableMediaAsync(cancellationToken);

    [Description("Overwrite and verify one removable disk with a raw image.")]
    public Task<McpMediaWriteResult> MediaWriteImageAsync(string image_path, int disk_index, string expected_unique_id,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.WriteRemovableMediaImageAsync(image_path, disk_index, expected_unique_id, request_id, cancellationToken);

    [Description("Erase and format one removable disk as FAT32.")]
    public Task<McpMediaFormatResult> MediaFormatFat32Async(int disk_index, string expected_unique_id, string label = "EMBEDDESK",
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.FormatRemovableMediaAsync(disk_index, expected_unique_id, label, request_id, cancellationToken);
    [Description("List saved VNC profiles available to desktop automation.")]
    public Task<IReadOnlyList<McpDesktopProfile>> DesktopProfilesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListDesktopProfilesAsync(cancellationToken);

    [Description("Open a VNC profile in a visible desktop tab.")]
    public Task<McpSessionInfo> DesktopOpenAsync(string profile_name, CancellationToken cancellationToken = default) =>
        mcpHost.OpenDesktopAsync(profile_name, cancellationToken);

    [Description("Capture the current VNC framebuffer as a PNG image.")]
    public async Task<CallToolResult> DesktopScreenshotAsync(string session_id, long after_frame_sequence = 0,
        int wait_ms = 3000, CancellationToken cancellationToken = default)
    {
        var screenshot = await mcpHost.CaptureDesktopScreenshotAsync(session_id, after_frame_sequence, wait_ms, cancellationToken);
        return new CallToolResult
        {
            Content = new List<ContentBlock> { ImageContentBlock.FromBytes(screenshot.PngBytes, screenshot.MimeType) },
            StructuredContent = JsonSerializer.SerializeToElement(new
            {
                sessionId = screenshot.SessionId,
                protocol = screenshot.Protocol,
                width = screenshot.Width,
                height = screenshot.Height,
                frameSequence = screenshot.FrameSequence,
                mimeType = screenshot.MimeType
            })
        };
    }

    [Description("Move, press, release, double-click or scroll the VNC pointer.")]
    public Task<McpDesktopInputResult> DesktopPointerAsync(string session_id, int x, int y, string action = "move",
        string button = "left", int amount = 1, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.DesktopPointerAsync(session_id, x, y, action, button, amount, request_id, cancellationToken);

    [Description("Click the VNC desktop at remote pixel coordinates.")]
    public Task<McpDesktopInputResult> DesktopClickAsync(string session_id, int x, int y, string button = "left",
        int count = 1, string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.DesktopPointerAsync(session_id, x, y, count >= 2 ? "double_click" : "click", button, 1, request_id, cancellationToken);

    [Description("Send one VNC key event.")]
    public Task<McpDesktopInputResult> DesktopKeyAsync(string session_id, string key, string action = "press",
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.DesktopKeyAsync(session_id, key, action, request_id, cancellationToken);

    [Description("Press a VNC key combination and release it in reverse order.")]
    public Task<McpDesktopInputResult> DesktopHotkeyAsync(string session_id, IReadOnlyList<string> keys,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.DesktopHotkeyAsync(session_id, keys, request_id, cancellationToken);

    [Description("Type UTF-8 text into the VNC desktop.")]
    public Task<McpDesktopInputResult> DesktopTextAsync(string session_id, string text, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.DesktopTextAsync(session_id, text, request_id, cancellationToken);

    [Description("Close a VNC desktop tab.")]
    public Task DesktopCloseAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.CloseDesktopAsync(session_id, cancellationToken);
    [Description("Run one managed iperf3 client test.")]
    public Task<McpIperf3Result> Iperf3RunAsync(string host, int port = 5201, int seconds = 10, bool reverse = false,
        bool udp = false, int block_bytes = 0, long bandwidth_bps = 0, int timeout_ms = 120000,
        CancellationToken cancellationToken = default) =>
        mcpHost.RunIperf3Async(host, port, seconds, reverse, udp, block_bytes, bandwidth_bps, timeout_ms, cancellationToken);

    [Description("Start a managed iperf3 server on a local address.")]
    public Task<McpSessionInfo> Iperf3ServerStartAsync(string listen_address = "127.0.0.1", int port = 5201,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.StartIperf3ServerAsync(listen_address, port, request_id, cancellationToken);

    [Description("Read an MCP-managed iperf3 server's state and last result.")]
    public Task<McpIperf3ServerStatus> Iperf3ServerStatusAsync(string session_id,
        CancellationToken cancellationToken = default) =>
        mcpHost.GetIperf3ServerStatusAsync(session_id, cancellationToken);

    [Description("Stop an MCP-managed iperf3 server.")]
    public Task Iperf3ServerStopAsync(string session_id, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.StopIperf3ServerAsync(session_id, request_id, cancellationToken);
    [Description("List active local IPv4 ranges.")]
    public Task<IReadOnlyList<McpNetworkRange>> NetworkRangesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListNetworkRangesAsync(cancellationToken);

    [Description("Discover devices on one local IPv4 subnet.")]
    public Task<McpNetworkDiscoveryResult> NetworkDiscoverAsync(string local_address, int concurrency = 64,
        CancellationToken cancellationToken = default) =>
        mcpHost.DiscoverNetworkAsync(local_address, concurrency, cancellationToken);

    [Description("Detect NAT behavior through STUN servers.")]
    public Task<McpNatResult> NatDetectAsync(IReadOnlyList<string>? servers = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.DetectNatAsync(servers ?? [], cancellationToken);

    [Description("Discover UPnP devices through SSDP.")]
    public Task<IReadOnlyList<McpUpnpDevice>> UpnpDiscoverAsync(string search_target = "ssdp:all",
        int duration_ms = 4000, CancellationToken cancellationToken = default) =>
        mcpHost.DiscoverUpnpAsync(search_target, duration_ms, cancellationToken);

    [Description("Return local system information.")]
    public Task<McpLocalSystemInfo> SystemInfoAsync(CancellationToken cancellationToken = default) =>
        mcpHost.GetLocalSystemInfoAsync(cancellationToken);
    [Description("List saved S3 profiles.")]
    public Task<IReadOnlyList<McpS3Profile>> S3ProfilesAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListS3ProfilesAsync(cancellationToken);

    [Description("List S3 buckets.")]
    public Task<IReadOnlyList<McpS3Bucket>> S3ListBucketsAsync(string profile_name,
        CancellationToken cancellationToken = default) =>
        mcpHost.ListS3BucketsAsync(profile_name, cancellationToken);

    [Description("List S3 objects under one prefix.")]
    public Task<McpS3ObjectPage> S3ListObjectsAsync(string profile_name, string bucket, string prefix = "",
        string? continuation_token = null, CancellationToken cancellationToken = default) =>
        mcpHost.ListS3ObjectsAsync(profile_name, bucket, prefix, continuation_token, cancellationToken);

    [Description("Start a cancellable S3 download task.")]
    public Task<McpS3TaskInfo> S3DownloadStartAsync(string profile_name, string bucket, string key,
        string local_path, bool overwrite = false, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.StartS3DownloadAsync(profile_name, bucket, key, local_path, overwrite, request_id, cancellationToken);

    [Description("Start a cancellable S3 upload task.")]
    public Task<McpS3TaskInfo> S3UploadStartAsync(string profile_name, string bucket, string key,
        string local_path, bool overwrite = false, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.StartS3UploadAsync(profile_name, bucket, key, local_path, overwrite, request_id, cancellationToken);

    [Description("Read an S3 transfer task.")]
    public Task<McpS3TaskInfo> S3TaskStatusAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.GetS3TaskStatusAsync(task_id, cancellationToken);

    [Description("Cancel an S3 transfer task.")]
    public Task<McpS3TaskInfo> S3TaskCancelAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.CancelS3TaskAsync(task_id, cancellationToken);

    [Description("Permanently delete one S3 object.")]
    public Task<McpS3DeleteResult> S3DeleteAsync(string profile_name, string bucket, string key,
        string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.DeleteS3ObjectAsync(profile_name, bucket, key, request_id, cancellationToken);
    [Description("Add HTTP or HTTPS downloads to the visible download manager.")]
    public Task<McpDownloadAddResult> DownloadAddAsync(IReadOnlyList<string> urls, string directory,
        int connections = 8, string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.AddDownloadsAsync(urls, directory, connections, request_id, cancellationToken);

    [Description("List download tasks.")]
    public Task<IReadOnlyList<McpDownloadTask>> DownloadListAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ListDownloadsAsync(cancellationToken);

    [Description("Pause one download task.")]
    public Task<McpDownloadTask> DownloadPauseAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.PauseDownloadAsync(task_id, cancellationToken);

    [Description("Resume one download task.")]
    public Task<McpDownloadTask> DownloadResumeAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.ResumeDownloadAsync(task_id, cancellationToken);

    [Description("Cancel one download task.")]
    public Task<McpDownloadTask> DownloadCancelAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.CancelDownloadAsync(task_id, cancellationToken);

    [Description("Clear finished download task records.")]
    public Task<McpDownloadClearResult> DownloadClearFinishedAsync(CancellationToken cancellationToken = default) =>
        mcpHost.ClearFinishedDownloadsAsync(cancellationToken);
    [Description("Start the LAN file server for one directory.")]
    public Task<McpLanServerInfo> LanStartServerAsync(string root, string name = "EmbedDesk 文件服务",
        int port = 0, CancellationToken cancellationToken = default) =>
        mcpHost.StartLanFileServerAsync(root, name, port, cancellationToken);

    [Description("Stop the LAN file server.")]
    public Task<McpLanServerInfo> LanStopServerAsync(CancellationToken cancellationToken = default) =>
        mcpHost.StopLanFileServerAsync(cancellationToken);

    [Description("Read LAN file server status.")]
    public Task<McpLanServerInfo> LanServerStatusAsync(CancellationToken cancellationToken = default) =>
        mcpHost.GetLanFileServerStatusAsync(cancellationToken);

    [Description("Discover LAN file servers.")]
    public Task<IReadOnlyList<McpLanServerDiscovery>> LanDiscoverAsync(int timeout_ms = 2000,
        CancellationToken cancellationToken = default) =>
        mcpHost.DiscoverLanFileServersAsync(timeout_ms, cancellationToken);

    [Description("List a LAN file server directory.")]
    public Task<IReadOnlyList<McpLanFileEntry>> LanListAsync(string address, string access_code,
        string relative_path = "", CancellationToken cancellationToken = default) =>
        mcpHost.ListLanFilesAsync(address, access_code, relative_path, cancellationToken);

    [Description("Start a resumable LAN upload task.")]
    public Task<McpLanTaskInfo> LanUploadStartAsync(string address, string access_code, string relative_path,
        string local_path, bool overwrite = false, int workers = 3, string? request_id = null,
        CancellationToken cancellationToken = default) =>
        mcpHost.StartLanUploadAsync(address, access_code, relative_path, local_path, overwrite, workers,
            request_id, cancellationToken);

    [Description("Start a resumable LAN download task.")]
    public Task<McpLanTaskInfo> LanDownloadStartAsync(string address, string access_code, string relative_path,
        string local_path, string? request_id = null, CancellationToken cancellationToken = default) =>
        mcpHost.StartLanDownloadAsync(address, access_code, relative_path, local_path, request_id, cancellationToken);

    [Description("Read a LAN file transfer task.")]
    public Task<McpLanTaskInfo> LanTaskStatusAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.GetLanTaskStatusAsync(task_id, cancellationToken);

    [Description("Cancel a LAN file transfer task.")]
    public Task<McpLanTaskInfo> LanTaskCancelAsync(string task_id, CancellationToken cancellationToken = default) =>
        mcpHost.CancelLanTaskAsync(task_id, cancellationToken);
    [Description("Open a PID debug session.")]
    public Task<McpDebugSessionInfo> PidOpenAsync(string transport = "serial", string host = "127.0.0.1",
        int port = 0, string port_name = "", int baud_rate = 115200, int data_bits = 8,
        string parity = "none", string stop_bits = "one", string flow_control = "none", string name = "Agent PID",
        CancellationToken cancellationToken = default) =>
        mcpHost.OpenPidAsync(transport, host, port, port_name, baud_rate, data_bits, parity, stop_bits,
            flow_control, name, cancellationToken);

    [Description("Read PID structured samples and channel state.")]
    public Task<McpPidSnapshot> PidSnapshotAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.GetPidSnapshotAsync(session_id, cancellationToken);

    [Description("Set PID coefficients.")]
    public Task<McpDebugCommandResult> PidSetParametersAsync(string session_id, int channel, float p = 1,
        float i = 0, float d = 0, CancellationToken cancellationToken = default) =>
        mcpHost.SetPidParametersAsync(session_id, channel, p, i, d, cancellationToken);

    [Description("Set a PID target value.")]
    public Task<McpDebugCommandResult> PidSetTargetAsync(string session_id, int channel, int target,
        CancellationToken cancellationToken = default) => mcpHost.SetPidTargetAsync(session_id, channel, target, cancellationToken);

    [Description("Set a PID control period.")]
    public Task<McpDebugCommandResult> PidSetPeriodAsync(string session_id, int channel, uint period,
        CancellationToken cancellationToken = default) => mcpHost.SetPidPeriodAsync(session_id, channel, period, cancellationToken);

    [Description("Start, stop or reset a PID channel.")]
    public Task<McpDebugCommandResult> PidControlAsync(string session_id, int channel, string action,
        CancellationToken cancellationToken = default) => mcpHost.ControlPidAsync(session_id, channel, action, cancellationToken);

    [Description("Clear retained PID samples.")]
    public Task<McpDebugCommandResult> PidClearAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.ClearPidSamplesAsync(session_id, cancellationToken);

    [Description("Export retained PID samples as CSV.")]
    public Task<McpDebugCommandResult> PidExportAsync(string session_id, string path, bool include_filtered = false,
        CancellationToken cancellationToken = default) => mcpHost.ExportPidCsvAsync(session_id, path, include_filtered, cancellationToken);

    [Description("Close a PID debug session.")]
    public Task PidCloseAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.ClosePidAsync(session_id, cancellationToken);

    [Description("Open a camera debug session.")]
    public Task<McpDebugSessionInfo> CameraOpenAsync(string transport = "serial", string host = "127.0.0.1",
        int port = 0, string port_name = "", int baud_rate = 115200, int data_bits = 8,
        string parity = "none", string stop_bits = "one", string flow_control = "none", string name = "Agent Camera",
        CancellationToken cancellationToken = default) =>
        mcpHost.OpenCameraAsync(transport, host, port, port_name, baud_rate, data_bits, parity, stop_bits,
            flow_control, name, cancellationToken);

    [Description("Read camera structured status.")]
    public Task<McpCameraStatus> CameraStatusAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.GetCameraStatusAsync(session_id, cancellationToken);

    [Description("Capture the latest camera frame as PNG.")]
    public Task<McpCameraFrame> CameraCaptureAsync(string session_id, int device = 0, int wait_ms = 2000,
        CancellationToken cancellationToken = default) => mcpHost.CaptureCameraFrameAsync(session_id, device, wait_ms, cancellationToken);

    [Description("Read one camera register.")]
    public Task<McpDebugRegisterResult> CameraRegisterReadAsync(string session_id, int device, uint address,
        int address_width = 1, int value_width = 1, CancellationToken cancellationToken = default) =>
        mcpHost.ReadCameraRegisterAsync(session_id, device, address, address_width, value_width, cancellationToken);

    [Description("Write one camera register.")]
    public Task<McpDebugRegisterResult> CameraRegisterWriteAsync(string session_id, int device, uint address,
        uint value, int address_width = 1, int value_width = 1, CancellationToken cancellationToken = default) =>
        mcpHost.WriteCameraRegisterAsync(session_id, device, address, value, address_width, value_width, cancellationToken);

    [Description("Close a camera debug session.")]
    public Task CameraCloseAsync(string session_id, CancellationToken cancellationToken = default) =>
        mcpHost.CloseCameraAsync(session_id, cancellationToken);
    [Description("Run an ICMP or TCP probe.")]
    public Task<McpProbeResult> ProbePingAsync(string host, int? tcp_port = null, string address_family = "any",
        string? local_address = null, int packet_size = 32, CancellationToken cancellationToken = default) =>
        mcpHost.ProbePingAsync(host, tcp_port, address_family, local_address, packet_size, cancellationToken);

    [Description("Check TCP ports and return open endpoints.")]
    public Task<McpPortScanResult> ProbeTcpPortsAsync(string host, string ports, int timeout_ms = 3000,
        int concurrency = 16, string address_family = "any", CancellationToken cancellationToken = default) =>
        mcpHost.ScanTcpPortsAsync(host, ports, timeout_ms, concurrency, address_family, cancellationToken);

    [Description("Run a bounded route trace.")]
    public Task<McpTraceResult> ProbeTraceAsync(string host, string address_family = "any", int max_hops = 30,
        int timeout_ms = 1500, bool resolve_names = false, CancellationToken cancellationToken = default) =>
        mcpHost.TraceRouteAsync(host, address_family, max_hops, timeout_ms, resolve_names, cancellationToken);

    [Description("Run a DNS query.")]
    public Task<McpDnsResult> ProbeDnsAsync(string query, string record_type = "A", string server = "223.5.5.5",
        int port = 53, bool use_tcp = false, bool use_https = false, int timeout_ms = 2000,
        CancellationToken cancellationToken = default) =>
        mcpHost.QueryDnsAsync(query, record_type, server, port, use_tcp, use_https, timeout_ms, cancellationToken);

    [Description("Inspect a TLS certificate.")]
    public Task<McpTlsResult> ProbeTlsAsync(string host, int port = 443, string? server_name = null,
        int timeout_ms = 5000, bool check_revocation = false, CancellationToken cancellationToken = default) =>
        mcpHost.InspectTlsAsync(host, port, server_name, timeout_ms, check_revocation, cancellationToken);
}