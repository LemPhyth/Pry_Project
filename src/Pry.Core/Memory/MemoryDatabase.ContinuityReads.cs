using System.Text.Json;
using Pry.Core.Models;

namespace Pry.Core.Memory;

public sealed partial class MemoryDatabase
{
    public async Task<IReadOnlyList<ChatMessage>> EligibleNarrativeHistoryAsync(IReadOnlyList<ChatMessage> messages,
        CancellationToken token = default)
    {
        if (messages.Count == 0) return messages;
        await using var connection = await OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT message_id FROM narrative_invalid_message_sources WHERE message_id IN(SELECT value FROM json_each($ids))";
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(messages.Select(x => x.Id)));
        var invalid = new HashSet<long>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) invalid.Add(reader.GetInt64(0));
        // Visible historical chat remains a record of actual delivery, but is no longer a model context source.
        return messages.Where(x => !invalid.Contains(x.Id)).ToArray();
    }
    public async Task<string?> FindNarrativeInstanceAsync(string characterId, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT instance_id FROM character_instance WHERE local_user_id='local' AND character_id=$id";
        cmd.Parameters.AddWithValue("$id", characterId);
        return await cmd.ExecuteScalarAsync(token) as string;
    }
    public async Task<long> NarrativeForgetBoundaryAsync(string characterId, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE((SELECT privacy_forget_before FROM memory_scopes WHERE scope_key=$scope),0)";
        cmd.Parameters.AddWithValue("$scope", MemoryScope.ForCharacter(characterId).Key);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }
}
