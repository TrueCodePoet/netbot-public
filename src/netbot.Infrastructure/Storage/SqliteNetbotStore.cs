using System.Text.Json;
using Microsoft.Data.Sqlite;
using netbot.Core.Channels;
using netbot.Core.Storage;

namespace netbot.Infrastructure.Storage;

public sealed class SqliteNetbotStore : INetbotStore
{
    private readonly string databasePath;
    private readonly string connectionString;
    private bool initialized;

    public SqliteNetbotStore(string rootPath)
    {
        var storeDir = Path.Combine(rootPath, "store");
        Directory.CreateDirectory(storeDir);
        databasePath = Path.Combine(storeDir, "messages.db");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
                await EnsureMigrationsTableAsync(connection, cancellationToken);

                foreach (var migration in Migrations)
                {
                        if (await IsMigrationAppliedAsync(connection, migration.Version, cancellationToken))
                        {
                                continue;
                        }

                        await ApplyMigrationAsync(connection, migration, cancellationToken);
                }

        initialized = true;
    }

    public async Task StoreChatMetadataAsync(string chatJid, DateTimeOffset timestamp, string? name = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO chats (jid, name, last_message_time)
            VALUES ($jid, COALESCE($name, $jid), $timestamp)
            ON CONFLICT(jid) DO UPDATE SET
              name = COALESCE($name, chats.name),
              last_message_time = CASE
                WHEN chats.last_message_time IS NULL THEN $timestamp
                WHEN chats.last_message_time < $timestamp THEN $timestamp
                ELSE chats.last_message_time
              END;
            """;
        command.Parameters.AddWithValue("$jid", chatJid);
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$timestamp", ToIso(timestamp));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ChatInfo>> GetAllChatsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var result = new List<ChatInfo>();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT jid, name, last_message_time FROM chats ORDER BY last_message_time DESC;";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var jid = reader.GetString(0);
            var name = reader.IsDBNull(1) ? jid : reader.GetString(1);
            var timestamp = reader.IsDBNull(2)
                ? DateTimeOffset.MinValue
                : ParseIso(reader.GetString(2));

            result.Add(new ChatInfo(jid, name, timestamp));
        }

        return result;
    }

    public async Task StoreMessageAsync(NewMessage message, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await StoreChatMetadataAsync(message.ChatJid, message.Timestamp, null, cancellationToken);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO messages (id, chat_jid, sender, sender_name, content, timestamp, is_from_me, is_bot_message, route_metadata)
            VALUES ($id, $chatJid, $sender, $senderName, $content, $timestamp, $isFromMe, $isBotMessage, $routeMetadata);
            """;
        command.Parameters.AddWithValue("$id", message.Id);
        command.Parameters.AddWithValue("$chatJid", message.ChatJid);
        command.Parameters.AddWithValue("$sender", message.Sender);
        command.Parameters.AddWithValue("$senderName", message.SenderName);
        command.Parameters.AddWithValue("$content", message.Content);
        command.Parameters.AddWithValue("$timestamp", ToIso(message.Timestamp));
        command.Parameters.AddWithValue("$isFromMe", message.IsFromMe ? 1 : 0);
        command.Parameters.AddWithValue("$isBotMessage", message.IsBotMessage ? 1 : 0);
        command.Parameters.AddWithValue("$routeMetadata", (object?)SerializeRouteMetadata(message.Route) ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(IReadOnlyList<NewMessage> Messages, DateTimeOffset? NewTimestamp)> GetNewMessagesAsync(
        IReadOnlyCollection<string> jids,
        DateTimeOffset? lastTimestamp,
        string? processingGroupFolder = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (jids.Count == 0)
        {
            return (Array.Empty<NewMessage>(), lastTimestamp);
        }

        var placeholders = Enumerable.Range(0, jids.Count).Select(index => $"$jid{index}").ToArray();
        var commandText = $"""
            SELECT id, chat_jid, sender, sender_name, content, timestamp, is_from_me, is_bot_message, route_metadata
            FROM messages
            WHERE timestamp > $lastTimestamp
              AND chat_jid IN ({string.Join(",", placeholders)})
              AND is_bot_message = 0
                            AND NOT EXISTS (
                                        SELECT 1
                                        FROM router_message_claims claims
                                        WHERE claims.chat_jid = messages.chat_jid
                                            AND claims.message_id = messages.id
                                            AND claims.lease_expires_at > $now
                                            AND ($groupFolder = '' OR claims.group_folder = $groupFolder)
                            )
            ORDER BY timestamp;
            """;

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.Parameters.AddWithValue("$lastTimestamp", ToIso(lastTimestamp ?? DateTimeOffset.MinValue));
        command.Parameters.AddWithValue("$groupFolder", (object?)processingGroupFolder ?? string.Empty);
        command.Parameters.AddWithValue("$now", ToIso(DateTimeOffset.UtcNow));

        var index = 0;
        foreach (var jid in jids)
        {
            command.Parameters.AddWithValue($"$jid{index}", jid);
            index++;
        }

        var messages = new List<NewMessage>();
        DateTimeOffset? newest = lastTimestamp;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var timestamp = ParseIso(reader.GetString(5));
            if (newest is null || timestamp > newest.Value)
            {
                newest = timestamp;
            }

            messages.Add(MapMessage(reader, timestamp));
        }

        return (messages, newest);
    }

    public async Task ClaimMessageBatchAsync(
        string groupFolder,
        IReadOnlyCollection<NewMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (messages.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var leaseExpiresAt = now + (leaseDuration <= TimeSpan.Zero ? TimeSpan.FromMinutes(5) : leaseDuration);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var cleanupCommand = connection.CreateCommand();
        cleanupCommand.Transaction = transaction;
        cleanupCommand.CommandText = "DELETE FROM router_message_claims WHERE lease_expires_at <= $now;";
        cleanupCommand.Parameters.AddWithValue("$now", ToIso(now));
        await cleanupCommand.ExecuteNonQueryAsync(cancellationToken);

        foreach (var message in messages)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR REPLACE INTO router_message_claims (group_folder, chat_jid, message_id, message_timestamp, claimed_at, lease_expires_at)
                VALUES ($groupFolder, $chatJid, $messageId, $messageTimestamp, $claimedAt, $leaseExpiresAt);
                """;
            command.Parameters.AddWithValue("$groupFolder", groupFolder);
            command.Parameters.AddWithValue("$chatJid", message.ChatJid);
            command.Parameters.AddWithValue("$messageId", message.Id);
            command.Parameters.AddWithValue("$messageTimestamp", ToIso(message.Timestamp));
            command.Parameters.AddWithValue("$claimedAt", ToIso(now));
            command.Parameters.AddWithValue("$leaseExpiresAt", ToIso(leaseExpiresAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ReleaseMessageBatchAsync(
        string groupFolder,
        IReadOnlyCollection<NewMessage> messages,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (messages.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        foreach (var message in messages)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM router_message_claims
                WHERE group_folder = $groupFolder
                  AND chat_jid = $chatJid
                  AND message_id = $messageId;
                """;
            command.Parameters.AddWithValue("$groupFolder", groupFolder);
            command.Parameters.AddWithValue("$chatJid", message.ChatJid);
            command.Parameters.AddWithValue("$messageId", message.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NewMessage>> GetMessagesSinceAsync(
        string chatJid,
        DateTimeOffset? sinceTimestamp,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var messages = new List<NewMessage>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
                        SELECT id, chat_jid, sender, sender_name, content, timestamp, is_from_me, is_bot_message, route_metadata
            FROM messages
            WHERE chat_jid = $chatJid
              AND timestamp > $sinceTimestamp
              AND is_bot_message = 0
            ORDER BY timestamp;
            """;
        command.Parameters.AddWithValue("$chatJid", chatJid);
        command.Parameters.AddWithValue("$sinceTimestamp", ToIso(sinceTimestamp ?? DateTimeOffset.MinValue));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(MapMessage(reader));
        }

        return messages;
    }

    public async Task<IReadOnlyList<NewMessage>> GetChatMessagesAsync(
        string chatJid,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var effectiveLimit = Math.Clamp(limit, 1, 500);
        var messages = new List<NewMessage>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, chat_jid, sender, sender_name, content, timestamp, is_from_me, is_bot_message, route_metadata
            FROM messages
            WHERE chat_jid = $chatJid
            ORDER BY timestamp DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$chatJid", chatJid);
        command.Parameters.AddWithValue("$limit", effectiveLimit);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(MapMessage(reader));
        }

        messages.Reverse();
        return messages;
    }

    public async Task<string?> GetRouterStateAsync(string key, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM router_state WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result as string;
    }

    public async Task SetRouterStateAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO router_state (key, value) VALUES ($key, $value);";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllSessionsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var sessions = new Dictionary<string, string>(StringComparer.Ordinal);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT group_folder, session_id FROM sessions;";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sessions[reader.GetString(0)] = reader.GetString(1);
        }

        return sessions;
    }

    public async Task SetSessionAsync(string groupFolder, string sessionId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO sessions (group_folder, session_id) VALUES ($group, $session);";
        command.Parameters.AddWithValue("$group", groupFolder);
        command.Parameters.AddWithValue("$session", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteSessionAsync(string groupFolder, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sessions WHERE group_folder = $group;";
        command.Parameters.AddWithValue("$group", groupFolder);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ChannelEndpoint>> GetChannelEndpointsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var endpoints = new List<ChannelEndpoint>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT endpoint_id, channel_id, display_name, account_id, enabled, settings_json, secret_bindings_json, created_at, updated_at
            FROM channel_endpoints
            ORDER BY channel_id, endpoint_id;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            endpoints.Add(new ChannelEndpoint(
                EndpointId: reader.GetString(0),
                ChannelId: reader.GetString(1),
                DisplayName: reader.GetString(2),
                AccountId: reader.IsDBNull(3) ? null : reader.GetString(3),
                Enabled: !reader.IsDBNull(4) && reader.GetInt64(4) == 1,
                SettingsJson: reader.IsDBNull(5) ? null : reader.GetString(5),
                SecretBindingsJson: reader.IsDBNull(6) ? null : reader.GetString(6),
                CreatedAt: ParseIso(reader.GetString(7)),
                UpdatedAt: ParseIso(reader.GetString(8))));
        }

        return endpoints;
    }

    public async Task<ChannelEndpoint?> GetChannelEndpointAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT endpoint_id, channel_id, display_name, account_id, enabled, settings_json, secret_bindings_json, created_at, updated_at
            FROM channel_endpoints
            WHERE endpoint_id = $endpointId;
            """;
        command.Parameters.AddWithValue("$endpointId", endpointId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ChannelEndpoint(
            EndpointId: reader.GetString(0),
            ChannelId: reader.GetString(1),
            DisplayName: reader.GetString(2),
            AccountId: reader.IsDBNull(3) ? null : reader.GetString(3),
            Enabled: !reader.IsDBNull(4) && reader.GetInt64(4) == 1,
            SettingsJson: reader.IsDBNull(5) ? null : reader.GetString(5),
            SecretBindingsJson: reader.IsDBNull(6) ? null : reader.GetString(6),
            CreatedAt: ParseIso(reader.GetString(7)),
            UpdatedAt: ParseIso(reader.GetString(8)));
    }

    public async Task SetChannelEndpointAsync(ChannelEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO channel_endpoints (endpoint_id, channel_id, display_name, account_id, enabled, settings_json, secret_bindings_json, created_at, updated_at)
            VALUES ($endpointId, $channelId, $displayName, $accountId, $enabled, $settingsJson, $secretBindingsJson, $createdAt, $updatedAt);
            """;
        command.Parameters.AddWithValue("$endpointId", endpoint.EndpointId);
        command.Parameters.AddWithValue("$channelId", endpoint.ChannelId);
        command.Parameters.AddWithValue("$displayName", endpoint.DisplayName);
        command.Parameters.AddWithValue("$accountId", (object?)endpoint.AccountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$enabled", endpoint.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("$settingsJson", (object?)endpoint.SettingsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$secretBindingsJson", (object?)endpoint.SecretBindingsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", ToIso(endpoint.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToIso(endpoint.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteChannelEndpointAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM channel_endpoints WHERE endpoint_id = $endpointId;";
        command.Parameters.AddWithValue("$endpointId", endpointId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, RegisteredGroup>> GetAllRegisteredGroupsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var groups = new Dictionary<string, RegisteredGroup>(StringComparer.Ordinal);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT jid, name, folder, trigger_pattern, added_at, container_config, requires_trigger, allow_from, parent_folder, is_ephemeral, agent_session_id, agent_id, agent_api_key_hash, last_heartbeat_at, last_heartbeat_status, last_heartbeat_details FROM registered_groups;";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var allowFromJson = reader.IsDBNull(7) ? null : reader.GetString(7);
            var allowFrom = allowFromJson is null
                ? null
                : JsonSerializer.Deserialize<List<string>>(allowFromJson);

            groups[reader.GetString(0)] = new RegisteredGroup(
                Name: reader.GetString(1),
                Folder: reader.GetString(2),
                TriggerPattern: reader.GetString(3),
                AddedAt: ParseIso(reader.GetString(4)),
                ContainerConfigJson: reader.IsDBNull(5) ? null : reader.GetString(5),
                RequiresTrigger: !reader.IsDBNull(6) && reader.GetInt64(6) == 1,
                AllowFrom: allowFrom,
                ParentFolder: reader.IsDBNull(8) ? null : reader.GetString(8),
                IsEphemeral: !reader.IsDBNull(9) && reader.GetInt64(9) == 1,
                AgentSessionId: reader.IsDBNull(10) ? null : reader.GetString(10),
                AgentId: reader.IsDBNull(11) ? reader.GetString(2) : reader.GetString(11),
                AgentApiKeyHash: reader.IsDBNull(12) ? null : reader.GetString(12),
                LastHeartbeatAt: reader.IsDBNull(13) ? null : ParseIso(reader.GetString(13)),
                LastHeartbeatStatus: reader.IsDBNull(14) ? null : reader.GetString(14),
                LastHeartbeatDetailsJson: reader.IsDBNull(15) ? null : reader.GetString(15));
        }

        return groups;
    }

    public async Task SetRegisteredGroupAsync(string jid, RegisteredGroup group, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO registered_groups (jid, name, folder, trigger_pattern, added_at, container_config, requires_trigger, allow_from, parent_folder, is_ephemeral, agent_session_id, agent_id, agent_api_key_hash, last_heartbeat_at, last_heartbeat_status, last_heartbeat_details)
            VALUES ($jid, $name, $folder, $trigger, $addedAt, $config, $requiresTrigger, $allowFrom, $parentFolder, $isEphemeral, $agentSessionId, $agentId, $agentApiKeyHash, $lastHeartbeatAt, $lastHeartbeatStatus, $lastHeartbeatDetails);
            """;
        command.Parameters.AddWithValue("$jid", jid);
        command.Parameters.AddWithValue("$name", group.Name);
        command.Parameters.AddWithValue("$folder", group.Folder);
        command.Parameters.AddWithValue("$trigger", group.TriggerPattern);
        command.Parameters.AddWithValue("$addedAt", ToIso(group.AddedAt));
        command.Parameters.AddWithValue("$config", (object?)group.ContainerConfigJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$requiresTrigger", group.RequiresTrigger ? 1 : 0);
        var allowFromJson = group.AllowFrom is null ? null : JsonSerializer.Serialize(group.AllowFrom);
        command.Parameters.AddWithValue("$allowFrom", (object?)allowFromJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$parentFolder", (object?)group.ParentFolder ?? DBNull.Value);
        command.Parameters.AddWithValue("$isEphemeral", group.IsEphemeral ? 1 : 0);
        command.Parameters.AddWithValue("$agentSessionId", (object?)group.AgentSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$agentId", group.AgentId ?? group.Folder);
        command.Parameters.AddWithValue("$agentApiKeyHash", (object?)group.AgentApiKeyHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastHeartbeatAt", (object?)ToIso(group.LastHeartbeatAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastHeartbeatStatus", (object?)group.LastHeartbeatStatus ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastHeartbeatDetails", (object?)group.LastHeartbeatDetailsJson ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RouteBinding>> GetRouteBindingsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var bindings = new List<RouteBinding>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT binding_id, agent_id, channel_id, instance_id, chat_jid, priority, enabled, created_at, updated_at
            FROM route_bindings
            ORDER BY priority, binding_id;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            bindings.Add(new RouteBinding(
                BindingId: reader.GetString(0),
                AgentId: reader.GetString(1),
                ChannelId: reader.IsDBNull(2) ? null : reader.GetString(2),
                InstanceId: reader.IsDBNull(3) ? null : reader.GetString(3),
                ChatJid: reader.IsDBNull(4) ? null : reader.GetString(4),
                Priority: reader.IsDBNull(5) ? 100 : reader.GetInt32(5),
                Enabled: !reader.IsDBNull(6) && reader.GetInt64(6) == 1,
                CreatedAt: ParseIso(reader.GetString(7)),
                UpdatedAt: ParseIso(reader.GetString(8))));
        }

        return bindings;
    }

    public async Task<RouteBinding?> GetRouteBindingAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT binding_id, agent_id, channel_id, instance_id, chat_jid, priority, enabled, created_at, updated_at
            FROM route_bindings
            WHERE binding_id = $bindingId;
            """;
        command.Parameters.AddWithValue("$bindingId", bindingId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new RouteBinding(
            BindingId: reader.GetString(0),
            AgentId: reader.GetString(1),
            ChannelId: reader.IsDBNull(2) ? null : reader.GetString(2),
            InstanceId: reader.IsDBNull(3) ? null : reader.GetString(3),
            ChatJid: reader.IsDBNull(4) ? null : reader.GetString(4),
            Priority: reader.IsDBNull(5) ? 100 : reader.GetInt32(5),
            Enabled: !reader.IsDBNull(6) && reader.GetInt64(6) == 1,
            CreatedAt: ParseIso(reader.GetString(7)),
            UpdatedAt: ParseIso(reader.GetString(8)));
    }

    public async Task SetRouteBindingAsync(RouteBinding binding, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO route_bindings (binding_id, agent_id, channel_id, instance_id, chat_jid, priority, enabled, created_at, updated_at)
            VALUES ($bindingId, $agentId, $channelId, $instanceId, $chatJid, $priority, $enabled, $createdAt, $updatedAt);
            """;
        command.Parameters.AddWithValue("$bindingId", binding.BindingId);
        command.Parameters.AddWithValue("$agentId", binding.AgentId);
        command.Parameters.AddWithValue("$channelId", (object?)binding.ChannelId ?? DBNull.Value);
        command.Parameters.AddWithValue("$instanceId", (object?)binding.InstanceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$chatJid", (object?)binding.ChatJid ?? DBNull.Value);
        command.Parameters.AddWithValue("$priority", binding.Priority);
        command.Parameters.AddWithValue("$enabled", binding.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("$createdAt", ToIso(binding.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToIso(binding.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteRouteBindingAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM route_bindings WHERE binding_id = $bindingId;";
        command.Parameters.AddWithValue("$bindingId", bindingId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentLinkPolicy>> GetAgentLinkPoliciesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var policies = new List<AgentLinkPolicy>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT source_agent_id, target_agent_id, allow_messages, allow_external_delivery, allowed_channel_ids, created_at, updated_at
            FROM agent_link_policies
            ORDER BY source_agent_id, target_agent_id;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            policies.Add(new AgentLinkPolicy(
                SourceAgentId: reader.GetString(0),
                TargetAgentId: reader.GetString(1),
                AllowMessages: !reader.IsDBNull(2) && reader.GetInt64(2) == 1,
                AllowExternalDelivery: !reader.IsDBNull(3) && reader.GetInt64(3) == 1,
                AllowedChannelIds: reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<List<string>>(reader.GetString(4)),
                CreatedAt: ParseIso(reader.GetString(5)),
                UpdatedAt: ParseIso(reader.GetString(6))));
        }

        return policies;
    }

    public async Task<AgentLinkPolicy?> GetAgentLinkPolicyAsync(string sourceAgentId, string targetAgentId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT source_agent_id, target_agent_id, allow_messages, allow_external_delivery, allowed_channel_ids, created_at, updated_at
            FROM agent_link_policies
            WHERE source_agent_id = $sourceAgentId AND target_agent_id = $targetAgentId;
            """;
        command.Parameters.AddWithValue("$sourceAgentId", sourceAgentId);
        command.Parameters.AddWithValue("$targetAgentId", targetAgentId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AgentLinkPolicy(
            SourceAgentId: reader.GetString(0),
            TargetAgentId: reader.GetString(1),
            AllowMessages: !reader.IsDBNull(2) && reader.GetInt64(2) == 1,
            AllowExternalDelivery: !reader.IsDBNull(3) && reader.GetInt64(3) == 1,
            AllowedChannelIds: reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<List<string>>(reader.GetString(4)),
            CreatedAt: ParseIso(reader.GetString(5)),
            UpdatedAt: ParseIso(reader.GetString(6)));
    }

    public async Task SetAgentLinkPolicyAsync(AgentLinkPolicy policy, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO agent_link_policies (source_agent_id, target_agent_id, allow_messages, allow_external_delivery, allowed_channel_ids, created_at, updated_at)
            VALUES ($sourceAgentId, $targetAgentId, $allowMessages, $allowExternalDelivery, $allowedChannelIds, $createdAt, $updatedAt);
            """;
        command.Parameters.AddWithValue("$sourceAgentId", policy.SourceAgentId);
        command.Parameters.AddWithValue("$targetAgentId", policy.TargetAgentId);
        command.Parameters.AddWithValue("$allowMessages", policy.AllowMessages ? 1 : 0);
        command.Parameters.AddWithValue("$allowExternalDelivery", policy.AllowExternalDelivery ? 1 : 0);
        command.Parameters.AddWithValue("$allowedChannelIds", (object?)SerializeStringList(policy.AllowedChannelIds) ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", ToIso(policy.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToIso(policy.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAgentLinkPolicyAsync(string sourceAgentId, string targetAgentId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agent_link_policies WHERE source_agent_id = $sourceAgentId AND target_agent_id = $targetAgentId;";
        command.Parameters.AddWithValue("$sourceAgentId", sourceAgentId);
        command.Parameters.AddWithValue("$targetAgentId", targetAgentId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ControlAdminRecord>> GetAllControlAdminsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var admins = new List<ControlAdminRecord>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT admin_id, display_name, bootstrap_token_hash, created_at, last_login_at FROM control_admins ORDER BY created_at;";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            admins.Add(new ControlAdminRecord(
                AdminId: reader.GetString(0),
                DisplayName: reader.GetString(1),
                BootstrapTokenHash: reader.GetString(2),
                CreatedAt: ParseIso(reader.GetString(3)),
                LastLoginAt: reader.IsDBNull(4) ? null : ParseIso(reader.GetString(4))));
        }

        return admins;
    }

    public async Task<ControlAdminRecord?> GetControlAdminByIdAsync(string adminId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT admin_id, display_name, bootstrap_token_hash, created_at, last_login_at FROM control_admins WHERE admin_id = $adminId;";
        command.Parameters.AddWithValue("$adminId", adminId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ControlAdminRecord(
            AdminId: reader.GetString(0),
            DisplayName: reader.GetString(1),
            BootstrapTokenHash: reader.GetString(2),
            CreatedAt: ParseIso(reader.GetString(3)),
            LastLoginAt: reader.IsDBNull(4) ? null : ParseIso(reader.GetString(4)));
    }

    public async Task SetControlAdminAsync(ControlAdminRecord admin, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO control_admins (admin_id, display_name, bootstrap_token_hash, created_at, last_login_at)
            VALUES ($adminId, $displayName, $bootstrapTokenHash, $createdAt, $lastLoginAt);
            """;
        command.Parameters.AddWithValue("$adminId", admin.AdminId);
        command.Parameters.AddWithValue("$displayName", admin.DisplayName);
        command.Parameters.AddWithValue("$bootstrapTokenHash", admin.BootstrapTokenHash);
        command.Parameters.AddWithValue("$createdAt", ToIso(admin.CreatedAt));
        command.Parameters.AddWithValue("$lastLoginAt", (object?)ToIso(admin.LastLoginAt) ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateControlAdminLastLoginAsync(string adminId, DateTimeOffset loginAt, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE control_admins SET last_login_at = $lastLoginAt WHERE admin_id = $adminId;";
        command.Parameters.AddWithValue("$adminId", adminId);
        command.Parameters.AddWithValue("$lastLoginAt", ToIso(loginAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteRegisteredGroupAsync(string jid, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM registered_groups WHERE jid = $jid;";
        command.Parameters.AddWithValue("$jid", jid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateTaskAsync(ScheduledTask task, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO scheduled_tasks (id, group_folder, chat_jid, prompt, schedule_type, schedule_value, context_mode, next_run, last_run, last_result, status, created_at, last_status, last_error, last_duration_ms, consecutive_failure_count, disabled_at, last_attempted_at)
            VALUES ($id, $groupFolder, $chatJid, $prompt, $scheduleType, $scheduleValue, $contextMode, $nextRun, $lastRun, $lastResult, $status, $createdAt, $lastStatus, $lastError, $lastDurationMs, $consecutiveFailureCount, $disabledAt, $lastAttemptedAt);
            """;
        command.Parameters.AddWithValue("$id", task.Id);
        command.Parameters.AddWithValue("$groupFolder", task.GroupFolder);
        command.Parameters.AddWithValue("$chatJid", task.ChatJid);
        command.Parameters.AddWithValue("$prompt", task.Prompt);
        command.Parameters.AddWithValue("$scheduleType", task.ScheduleType);
        command.Parameters.AddWithValue("$scheduleValue", task.ScheduleValue);
        command.Parameters.AddWithValue("$contextMode", task.ContextMode);
        command.Parameters.AddWithValue("$nextRun", (object?)ToIso(task.NextRun) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastRun", (object?)ToIso(task.LastRun) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastResult", (object?)task.LastResult ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", task.Status);
        command.Parameters.AddWithValue("$createdAt", ToIso(task.CreatedAt));
        command.Parameters.AddWithValue("$lastStatus", (object?)task.LastStatus ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastError", (object?)task.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastDurationMs", (object?)task.LastDurationMs ?? DBNull.Value);
        command.Parameters.AddWithValue("$consecutiveFailureCount", task.ConsecutiveFailureCount);
        command.Parameters.AddWithValue("$disabledAt", (object?)ToIso(task.DisabledAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastAttemptedAt", (object?)ToIso(task.LastAttemptedAt) ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ScheduledTask?> GetTaskByIdAsync(string taskId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, group_folder, chat_jid, prompt, schedule_type, schedule_value, context_mode, next_run, last_run, last_result, status, created_at, last_status, last_error, last_duration_ms, consecutive_failure_count, disabled_at, last_attempted_at
            FROM scheduled_tasks
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", taskId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return MapTask(reader);
    }

    public async Task<IReadOnlyList<ScheduledTask>> GetAllTasksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var tasks = new List<ScheduledTask>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, group_folder, chat_jid, prompt, schedule_type, schedule_value, context_mode, next_run, last_run, last_result, status, created_at, last_status, last_error, last_duration_ms, consecutive_failure_count, disabled_at, last_attempted_at
            FROM scheduled_tasks
            ORDER BY created_at DESC;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tasks.Add(MapTask(reader));
        }

        return tasks;
    }

    public async Task<IReadOnlyList<ScheduledTask>> GetDueTasksAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var dueTasks = new List<ScheduledTask>();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
                        SELECT id, group_folder, chat_jid, prompt, schedule_type, schedule_value, context_mode, next_run, last_run, last_result, status, created_at, last_status, last_error, last_duration_ms, consecutive_failure_count, disabled_at, last_attempted_at
            FROM scheduled_tasks
            WHERE status = 'active'
              AND next_run IS NOT NULL
              AND next_run <= $now
                            AND (claim_expires_at IS NULL OR claim_expires_at <= $now)
            ORDER BY next_run;
            """;
        command.Parameters.AddWithValue("$now", ToIso(now));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            dueTasks.Add(MapTask(reader));
        }

        return dueTasks;
    }

    public async Task<IReadOnlyList<ScheduledTask>> ClaimDueTasksAsync(
        DateTimeOffset now,
        string claimOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var leaseExpiresAt = now.Add(leaseDuration);
        var candidates = new List<ScheduledTask>();
        var claimedTasks = new List<ScheduledTask>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        var selectCommand = connection.CreateCommand();
        selectCommand.Transaction = transaction;
        selectCommand.CommandText = """
            SELECT id, group_folder, chat_jid, prompt, schedule_type, schedule_value, context_mode, next_run, last_run, last_result, status, created_at, last_status, last_error, last_duration_ms, consecutive_failure_count, disabled_at, last_attempted_at
            FROM scheduled_tasks
            WHERE status = 'active'
              AND next_run IS NOT NULL
              AND next_run <= $now
              AND (claim_expires_at IS NULL OR claim_expires_at <= $now)
            ORDER BY next_run;
            """;
        selectCommand.Parameters.AddWithValue("$now", ToIso(now));

        await using (var reader = await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(MapTask(reader));
            }
        }

        foreach (var candidate in candidates)
        {
            var claimCommand = connection.CreateCommand();
            claimCommand.Transaction = transaction;
            claimCommand.CommandText = """
                UPDATE scheduled_tasks
                SET claim_owner = $claimOwner,
                    claimed_at = $claimedAt,
                    claim_expires_at = $claimExpiresAt
                WHERE id = $id
                  AND status = 'active'
                  AND next_run IS NOT NULL
                  AND next_run <= $now
                  AND (claim_expires_at IS NULL OR claim_expires_at <= $now);
                """;
            claimCommand.Parameters.AddWithValue("$id", candidate.Id);
            claimCommand.Parameters.AddWithValue("$claimOwner", claimOwner);
            claimCommand.Parameters.AddWithValue("$claimedAt", ToIso(now));
            claimCommand.Parameters.AddWithValue("$claimExpiresAt", ToIso(leaseExpiresAt));
            claimCommand.Parameters.AddWithValue("$now", ToIso(now));

            var rowsChanged = await claimCommand.ExecuteNonQueryAsync(cancellationToken);
            if (rowsChanged == 1)
            {
                claimedTasks.Add(candidate);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return claimedTasks;
    }

    public async Task<DateTimeOffset?> GetNextTaskWakeAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MIN(
                CASE
                    WHEN claim_expires_at IS NOT NULL
                     AND claim_expires_at > $now
                     AND next_run <= $now
                    THEN claim_expires_at
                    ELSE next_run
                END)
            FROM scheduled_tasks
            WHERE status = 'active'
              AND next_run IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$now", ToIso(DateTimeOffset.UtcNow));

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is string nextRun ? ParseIso(nextRun) : null;
    }

    public async Task UpdateTaskAsync(string taskId, TaskUpdate update, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var setClauses = new List<string>();
        var parameters = new List<(string Name, object Value)>();

        void Add(string column, string name, object? value)
        {
            if (value is null)
            {
                return;
            }

            setClauses.Add($"{column} = {name}");
            parameters.Add((name, value));
        }

        Add("prompt", "$prompt", update.Prompt);
        Add("schedule_type", "$scheduleType", update.ScheduleType);
        Add("schedule_value", "$scheduleValue", update.ScheduleValue);
        Add("context_mode", "$contextMode", update.ContextMode);
        Add("status", "$status", update.Status);
        Add("last_result", "$lastResult", update.LastResult);
        Add("next_run", "$nextRun", ToIso(update.NextRun));
        Add("last_run", "$lastRun", ToIso(update.LastRun));

        if (!string.IsNullOrWhiteSpace(update.Status)
            && string.Equals(update.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            setClauses.Add("disabled_at = NULL");
            setClauses.Add("consecutive_failure_count = 0");
        }

        if (setClauses.Count == 0)
        {
            return;
        }

        setClauses.Add("claim_owner = NULL");
        setClauses.Add("claimed_at = NULL");
        setClauses.Add("claim_expires_at = NULL");

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = $"UPDATE scheduled_tasks SET {string.Join(", ", setClauses)} WHERE id = $id;";
        command.Parameters.AddWithValue("$id", taskId);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ApplyTaskExecutionStateAsync(string taskId, TaskExecutionStateUpdate update, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE scheduled_tasks
            SET next_run = $nextRun,
                last_run = $lastRun,
                last_result = $lastResult,
                status = $status,
                last_status = $lastStatus,
                last_error = $lastError,
                last_duration_ms = $lastDurationMs,
                consecutive_failure_count = $consecutiveFailureCount,
                disabled_at = $disabledAt,
                last_attempted_at = $lastAttemptedAt,
                claim_owner = NULL,
                claimed_at = NULL,
                claim_expires_at = NULL
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", taskId);
        command.Parameters.AddWithValue("$nextRun", (object?)ToIso(update.NextRun) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastRun", (object?)ToIso(update.LastRun) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastResult", (object?)update.LastResult ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", update.Status);
        command.Parameters.AddWithValue("$lastStatus", update.LastStatus);
        command.Parameters.AddWithValue("$lastError", (object?)update.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastDurationMs", (object?)update.LastDurationMs ?? DBNull.Value);
        command.Parameters.AddWithValue("$consecutiveFailureCount", update.ConsecutiveFailureCount);
        command.Parameters.AddWithValue("$disabledAt", (object?)ToIso(update.DisabledAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastAttemptedAt", ToIso(update.LastAttemptedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM scheduled_tasks WHERE id = $id;";
        command.Parameters.AddWithValue("$id", taskId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task LogTaskRunAsync(TaskRunLogEntry logEntry, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO task_run_logs (task_id, run_at, duration_ms, status, result, error)
            VALUES ($taskId, $runAt, $durationMs, $status, $result, $error);
            """;
        command.Parameters.AddWithValue("$taskId", logEntry.TaskId);
        command.Parameters.AddWithValue("$runAt", ToIso(logEntry.RunAt));
        command.Parameters.AddWithValue("$durationMs", logEntry.DurationMs);
        command.Parameters.AddWithValue("$status", logEntry.Status);
        command.Parameters.AddWithValue("$result", (object?)logEntry.Result ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)logEntry.Error ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TaskRunLogEntry>> GetTaskRunLogsAsync(string taskId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var logs = new List<TaskRunLogEntry>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT task_id, run_at, duration_ms, status, result, error FROM task_run_logs WHERE task_id = $taskId ORDER BY run_at;";
        command.Parameters.AddWithValue("$taskId", taskId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            logs.Add(new TaskRunLogEntry(
                TaskId: reader.GetString(0),
                RunAt: ParseIso(reader.GetString(1)),
                DurationMs: reader.GetInt32(2),
                Status: reader.GetString(3),
                Result: reader.IsDBNull(4) ? null : reader.GetString(4),
                Error: reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return logs;
    }

    public async Task UpdateTaskAfterRunAsync(string taskId, DateTimeOffset? nextRun, string? resultSummary, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE scheduled_tasks
            SET next_run = $nextRun,
                last_run = $lastRun,
                last_result = $lastResult,
                status = CASE WHEN schedule_type = 'once' THEN 'completed' ELSE status END,
                claim_owner = NULL,
                claimed_at = NULL,
                claim_expires_at = NULL
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", taskId);
        command.Parameters.AddWithValue("$nextRun", (object?)ToIso(nextRun) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastRun", ToIso(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$lastResult", (object?)resultSummary ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SystemHeartbeatRecord>> GetAllSystemHeartbeatsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var heartbeats = new List<SystemHeartbeatRecord>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT component_id, component_type, display_name, status, detail, last_seen_at, last_healthy_at, next_expected_at, metadata_json
            FROM system_heartbeats
            ORDER BY display_name, component_id;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            heartbeats.Add(MapSystemHeartbeat(reader));
        }

        return heartbeats;
    }

    public async Task<SystemHeartbeatRecord?> GetSystemHeartbeatAsync(string componentId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT component_id, component_type, display_name, status, detail, last_seen_at, last_healthy_at, next_expected_at, metadata_json
            FROM system_heartbeats
            WHERE component_id = $componentId;
            """;
        command.Parameters.AddWithValue("$componentId", componentId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return MapSystemHeartbeat(reader);
    }

    public async Task UpsertSystemHeartbeatAsync(SystemHeartbeatRecord heartbeat, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO system_heartbeats (component_id, component_type, display_name, status, detail, last_seen_at, last_healthy_at, next_expected_at, metadata_json)
            VALUES ($componentId, $componentType, $displayName, $status, $detail, $lastSeenAt, $lastHealthyAt, $nextExpectedAt, $metadataJson);
            """;
        command.Parameters.AddWithValue("$componentId", heartbeat.ComponentId);
        command.Parameters.AddWithValue("$componentType", heartbeat.ComponentType);
        command.Parameters.AddWithValue("$displayName", heartbeat.DisplayName);
        command.Parameters.AddWithValue("$status", heartbeat.Status);
        command.Parameters.AddWithValue("$detail", (object?)heartbeat.Detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastSeenAt", ToIso(heartbeat.LastSeenAt));
        command.Parameters.AddWithValue("$lastHealthyAt", (object?)ToIso(heartbeat.LastHealthyAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$nextExpectedAt", (object?)ToIso(heartbeat.NextExpectedAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$metadataJson", (object?)heartbeat.MetadataJson ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!initialized)
        {
            await InitializeAsync(cancellationToken);
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task EnsureMigrationsTableAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              version TEXT NOT NULL UNIQUE,
              applied_at TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> IsMigrationAppliedAsync(SqliteConnection connection, string version, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = $version;";
        command.Parameters.AddWithValue("$version", version);
        var count = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return count > 0;
    }

    private static async Task ApplyMigrationAsync(SqliteConnection connection, SchemaMigration migration, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();

        var migrationCommand = connection.CreateCommand();
        migrationCommand.Transaction = transaction;
        migrationCommand.CommandText = migration.Sql;
        await migrationCommand.ExecuteNonQueryAsync(cancellationToken);

        var recordCommand = connection.CreateCommand();
        recordCommand.Transaction = transaction;
        recordCommand.CommandText = "INSERT INTO schema_migrations (version, applied_at) VALUES ($version, $appliedAt);";
        recordCommand.Parameters.AddWithValue("$version", migration.Version);
        recordCommand.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await recordCommand.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    private static string ToIso(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O");
    }

    private static string? ToIso(DateTimeOffset? value)
    {
        return value is null ? null : ToIso(value.Value);
    }

    private static DateTimeOffset ParseIso(string value)
    {
        return DateTimeOffset.Parse(value, null, System.Globalization.DateTimeStyles.RoundtripKind);
    }

    private static ScheduledTask MapTask(SqliteDataReader reader)
    {
        return new ScheduledTask(
            Id: reader.GetString(0),
            GroupFolder: reader.GetString(1),
            ChatJid: reader.GetString(2),
            Prompt: reader.GetString(3),
            ScheduleType: reader.GetString(4),
            ScheduleValue: reader.GetString(5),
            ContextMode: reader.IsDBNull(6) ? "isolated" : reader.GetString(6),
            NextRun: reader.IsDBNull(7) ? null : ParseIso(reader.GetString(7)),
            LastRun: reader.IsDBNull(8) ? null : ParseIso(reader.GetString(8)),
            LastResult: reader.IsDBNull(9) ? null : reader.GetString(9),
            Status: reader.GetString(10),
                CreatedAt: ParseIso(reader.GetString(11)),
                LastStatus: reader.IsDBNull(12) ? null : reader.GetString(12),
                LastError: reader.IsDBNull(13) ? null : reader.GetString(13),
                LastDurationMs: reader.IsDBNull(14) ? null : reader.GetInt32(14),
                ConsecutiveFailureCount: reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
                DisabledAt: reader.IsDBNull(16) ? null : ParseIso(reader.GetString(16)),
                LastAttemptedAt: reader.IsDBNull(17) ? null : ParseIso(reader.GetString(17)));
    }

    private static NewMessage MapMessage(SqliteDataReader reader, DateTimeOffset? timestamp = null)
    {
        var resolvedTimestamp = timestamp ?? ParseIso(reader.GetString(5));
        return new NewMessage(
            Id: reader.GetString(0),
            ChatJid: reader.GetString(1),
            Sender: reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
            SenderName: reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
            Content: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
            Timestamp: resolvedTimestamp,
            IsFromMe: !reader.IsDBNull(6) && reader.GetInt64(6) == 1,
            IsBotMessage: !reader.IsDBNull(7) && reader.GetInt64(7) == 1,
            Route: reader.FieldCount <= 8 || reader.IsDBNull(8) ? null : ParseRouteMetadata(reader.GetString(8)));
    }

    private static string? SerializeRouteMetadata(MessageRouteMetadata? route)
        => route is null ? null : JsonSerializer.Serialize(route);

    private static MessageRouteMetadata? ParseRouteMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MessageRouteMetadata>(json);
        }
        catch
        {
            return null;
        }
    }

    private static string? SerializeStringList(IReadOnlyList<string>? values)
        => values is null ? null : JsonSerializer.Serialize(values);

            private static SystemHeartbeatRecord MapSystemHeartbeat(SqliteDataReader reader)
            {
            return new SystemHeartbeatRecord(
                ComponentId: reader.GetString(0),
                ComponentType: reader.GetString(1),
                DisplayName: reader.GetString(2),
                Status: reader.GetString(3),
                Detail: reader.IsDBNull(4) ? null : reader.GetString(4),
                LastSeenAt: ParseIso(reader.GetString(5)),
                LastHealthyAt: reader.IsDBNull(6) ? null : ParseIso(reader.GetString(6)),
                NextExpectedAt: reader.IsDBNull(7) ? null : ParseIso(reader.GetString(7)),
                MetadataJson: reader.IsDBNull(8) ? null : reader.GetString(8));
            }

        private sealed record SchemaMigration(string Version, string Sql);

        private static readonly IReadOnlyList<SchemaMigration> Migrations =
        [
                new SchemaMigration(
                        Version: "001_initial_schema",
                        Sql: """
                                CREATE TABLE IF NOT EXISTS chats (
                                    jid TEXT PRIMARY KEY,
                                    name TEXT,
                                    last_message_time TEXT
                                );

                                CREATE TABLE IF NOT EXISTS messages (
                                    id TEXT,
                                    chat_jid TEXT,
                                    sender TEXT,
                                    sender_name TEXT,
                                    content TEXT,
                                    timestamp TEXT,
                                    is_from_me INTEGER,
                                    is_bot_message INTEGER DEFAULT 0,
                                    PRIMARY KEY (id, chat_jid),
                                    FOREIGN KEY (chat_jid) REFERENCES chats(jid)
                                );
                                CREATE INDEX IF NOT EXISTS idx_messages_timestamp ON messages(timestamp);

                                CREATE TABLE IF NOT EXISTS scheduled_tasks (
                                    id TEXT PRIMARY KEY,
                                    group_folder TEXT NOT NULL,
                                    chat_jid TEXT NOT NULL,
                                    prompt TEXT NOT NULL,
                                    schedule_type TEXT NOT NULL,
                                    schedule_value TEXT NOT NULL,
                                    context_mode TEXT DEFAULT 'isolated',
                                    next_run TEXT,
                                    last_run TEXT,
                                    last_result TEXT,
                                    status TEXT DEFAULT 'active',
                                    created_at TEXT NOT NULL
                                );
                                CREATE INDEX IF NOT EXISTS idx_tasks_next_run ON scheduled_tasks(next_run);
                                CREATE INDEX IF NOT EXISTS idx_tasks_status ON scheduled_tasks(status);

                                CREATE TABLE IF NOT EXISTS system_heartbeats (
                                    component_id TEXT PRIMARY KEY,
                                    component_type TEXT NOT NULL,
                                    display_name TEXT NOT NULL,
                                    status TEXT NOT NULL,
                                    detail TEXT,
                                    last_seen_at TEXT NOT NULL,
                                    last_healthy_at TEXT,
                                    next_expected_at TEXT,
                                    metadata_json TEXT
                                );
                                CREATE INDEX IF NOT EXISTS idx_system_heartbeats_type ON system_heartbeats(component_type);

                                CREATE TABLE IF NOT EXISTS task_run_logs (
                                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                                    task_id TEXT NOT NULL,
                                    run_at TEXT NOT NULL,
                                    duration_ms INTEGER NOT NULL,
                                    status TEXT NOT NULL,
                                    result TEXT,
                                    error TEXT,
                                    FOREIGN KEY (task_id) REFERENCES scheduled_tasks(id)
                                );
                                CREATE INDEX IF NOT EXISTS idx_task_run_logs ON task_run_logs(task_id, run_at);

                                CREATE TABLE IF NOT EXISTS router_state (
                                    key TEXT PRIMARY KEY,
                                    value TEXT NOT NULL
                                );

                                CREATE TABLE IF NOT EXISTS sessions (
                                    group_folder TEXT PRIMARY KEY,
                                    session_id TEXT NOT NULL
                                );

                                CREATE TABLE IF NOT EXISTS registered_groups (
                                    jid TEXT PRIMARY KEY,
                                    name TEXT NOT NULL,
                                    folder TEXT NOT NULL UNIQUE,
                                    trigger_pattern TEXT NOT NULL,
                                    added_at TEXT NOT NULL,
                                    container_config TEXT,
                                    requires_trigger INTEGER DEFAULT 1
                                );
                                """),

                new SchemaMigration(
                        Version: "002_allow_from",
                        Sql: """
                                ALTER TABLE registered_groups ADD COLUMN allow_from TEXT;
                                """),

                new SchemaMigration(
                        Version: "003_sub_agents",
                        Sql: """
                                ALTER TABLE registered_groups ADD COLUMN parent_folder TEXT;
                                ALTER TABLE registered_groups ADD COLUMN is_ephemeral INTEGER DEFAULT 0;
                                ALTER TABLE registered_groups ADD COLUMN agent_session_id TEXT;
                        """),

                new SchemaMigration(
                    Version: "004_control_plane_identity",
                    Sql: """
                            ALTER TABLE registered_groups ADD COLUMN agent_id TEXT;
                            ALTER TABLE registered_groups ADD COLUMN agent_api_key_hash TEXT;
                            ALTER TABLE registered_groups ADD COLUMN last_heartbeat_at TEXT;
                            ALTER TABLE registered_groups ADD COLUMN last_heartbeat_status TEXT;
                            ALTER TABLE registered_groups ADD COLUMN last_heartbeat_details TEXT;

                            UPDATE registered_groups
                            SET agent_id = folder
                            WHERE agent_id IS NULL OR TRIM(agent_id) = '';

                            CREATE UNIQUE INDEX IF NOT EXISTS idx_registered_groups_agent_id ON registered_groups(agent_id);

                            CREATE TABLE IF NOT EXISTS control_admins (
                                admin_id TEXT PRIMARY KEY,
                                display_name TEXT NOT NULL,
                                bootstrap_token_hash TEXT NOT NULL,
                                created_at TEXT NOT NULL,
                                last_login_at TEXT
                            );
                            """)

                ,new SchemaMigration(
                    Version: "005_router_message_claims",
                    Sql: """
                            CREATE TABLE IF NOT EXISTS router_message_claims (
                                group_folder TEXT NOT NULL,
                                chat_jid TEXT NOT NULL,
                                message_id TEXT NOT NULL,
                                message_timestamp TEXT NOT NULL,
                                claimed_at TEXT NOT NULL,
                                lease_expires_at TEXT NOT NULL,
                                PRIMARY KEY (group_folder, chat_jid, message_id)
                            );

                            CREATE INDEX IF NOT EXISTS idx_router_message_claims_lease_expires_at
                            ON router_message_claims(lease_expires_at);
                            """)
                    ,new SchemaMigration(
                        Version: "006_scheduler_health",
                        Sql: """
                            ALTER TABLE scheduled_tasks ADD COLUMN last_status TEXT;
                            ALTER TABLE scheduled_tasks ADD COLUMN last_error TEXT;
                            ALTER TABLE scheduled_tasks ADD COLUMN last_duration_ms INTEGER;
                            ALTER TABLE scheduled_tasks ADD COLUMN consecutive_failure_count INTEGER DEFAULT 0;
                            ALTER TABLE scheduled_tasks ADD COLUMN disabled_at TEXT;
                            ALTER TABLE scheduled_tasks ADD COLUMN last_attempted_at TEXT;

                            UPDATE scheduled_tasks
                            SET consecutive_failure_count = 0
                            WHERE consecutive_failure_count IS NULL;

                            CREATE TABLE IF NOT EXISTS system_heartbeats (
                            component_id TEXT PRIMARY KEY,
                            component_type TEXT NOT NULL,
                            display_name TEXT NOT NULL,
                            status TEXT NOT NULL,
                            detail TEXT,
                            last_seen_at TEXT NOT NULL,
                            last_healthy_at TEXT,
                            next_expected_at TEXT,
                            metadata_json TEXT
                            );

                            CREATE INDEX IF NOT EXISTS idx_system_heartbeats_type
                            ON system_heartbeats(component_type);
                            """)
                        ,new SchemaMigration(
                            Version: "007_task_claims",
                            Sql: """
                                ALTER TABLE scheduled_tasks ADD COLUMN claim_owner TEXT;
                                ALTER TABLE scheduled_tasks ADD COLUMN claimed_at TEXT;
                                ALTER TABLE scheduled_tasks ADD COLUMN claim_expires_at TEXT;

                                CREATE INDEX IF NOT EXISTS idx_scheduled_tasks_claim_expires_at
                                ON scheduled_tasks(claim_expires_at);
                                """)
                        ,new SchemaMigration(
                            Version: "008_channel_routing_control_plane",
                            Sql: """
                                ALTER TABLE messages ADD COLUMN route_metadata TEXT;

                                CREATE TABLE IF NOT EXISTS channel_endpoints (
                                    endpoint_id TEXT PRIMARY KEY,
                                    channel_id TEXT NOT NULL,
                                    display_name TEXT NOT NULL,
                                    account_id TEXT,
                                    enabled INTEGER NOT NULL DEFAULT 1,
                                    settings_json TEXT,
                                    secret_bindings_json TEXT,
                                    created_at TEXT NOT NULL,
                                    updated_at TEXT NOT NULL
                                );
                                CREATE INDEX IF NOT EXISTS idx_channel_endpoints_channel_id
                                ON channel_endpoints(channel_id);

                                CREATE TABLE IF NOT EXISTS route_bindings (
                                    binding_id TEXT PRIMARY KEY,
                                    agent_id TEXT NOT NULL,
                                    channel_id TEXT,
                                    instance_id TEXT,
                                    chat_jid TEXT,
                                    priority INTEGER NOT NULL DEFAULT 100,
                                    enabled INTEGER NOT NULL DEFAULT 1,
                                    created_at TEXT NOT NULL,
                                    updated_at TEXT NOT NULL
                                );
                                CREATE INDEX IF NOT EXISTS idx_route_bindings_agent_id
                                ON route_bindings(agent_id, priority);

                                CREATE TABLE IF NOT EXISTS agent_link_policies (
                                    source_agent_id TEXT NOT NULL,
                                    target_agent_id TEXT NOT NULL,
                                    allow_messages INTEGER NOT NULL DEFAULT 1,
                                    allow_external_delivery INTEGER NOT NULL DEFAULT 0,
                                    allowed_channel_ids TEXT,
                                    created_at TEXT NOT NULL,
                                    updated_at TEXT NOT NULL,
                                    PRIMARY KEY (source_agent_id, target_agent_id)
                                );
                                """)
        ];
}