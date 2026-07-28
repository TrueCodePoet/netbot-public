using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using netbot.App;
using netbot.Api.Security;
using netbot.Core.Storage;
using netbot.Infrastructure.ControlPlane;

var builder = WebApplication.CreateBuilder(args);
var bindHost = builder.Configuration["NETBOT_CONTROL_BIND"] ?? "127.0.0.1";
var bindPort = builder.Configuration["NETBOT_CONTROL_PORT"] ?? "5078";
var rootPath = builder.Configuration["NETBOT_DATA_DIR"] ?? Directory.GetCurrentDirectory();
if (string.IsNullOrWhiteSpace(builder.Configuration["ASPNETCORE_URLS"]))
{
	builder.WebHost.UseUrls($"http://{bindHost}:{bindPort}");
}

var authConfiguration = ControlAuthConfiguration.Load(builder.Configuration);

builder.Services.AddSingleton(authConfiguration);
builder.Services.AddSingleton(new ControlPlaneIdentityService(rootPath, authConfiguration.BootstrapToken));
builder.Services.AddSingleton<ILocalSecureSecretStore>(_ => new LocalSecureSecretStore(rootPath));
builder.Services.AddSingleton<ControlPlaneRoutingService>(services => new ControlPlaneRoutingService(rootPath, services.GetRequiredService<ILocalSecureSecretStore>()));
builder.Services.AddSingleton<ControlTokenService>();
builder.Services.AddSingleton(new ControlPlaneStateService(rootPath));
builder.Services.AddSingleton(new ControlPlaneMutationService(rootPath));
builder.Services.AddSingleton(new RuntimeSessionChatService(rootPath));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
	.AddJwtBearer(options =>
	{
		options.TokenValidationParameters = authConfiguration.CreateValidationParameters();
	});
builder.Services.AddAuthorization();
builder.Services.AddProblemDetails();
builder.Services.AddControllers();

var app = builder.Build();

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok(new
{
	status = "ok",
	service = "netbot-api",
	timestamp = DateTimeOffset.UtcNow
}));

app.MapGet("/api/setup/status", async (
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
	Results.Ok(await identity.GetSetupStatusAsync(cancellationToken)));

app.MapPost("/api/setup/bootstrap-admin", async (
	[FromBody] BootstrapAdminRequest request,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var result = await identity.BootstrapAdminAsync(request.InstallToken, request.DisplayName, request.BootstrapToken, cancellationToken);
	return result.Success
		? Results.Ok(result)
		: Results.BadRequest(result);
});

app.MapPost("/api/auth/token", async (
	[FromBody] TokenExchangeRequest request,
	ControlTokenService tokenService,
	CancellationToken cancellationToken) =>
{
	var principal = await tokenService.AuthenticateAsync(request.BootstrapToken, cancellationToken);
	if (principal is null)
	{
		return Results.Unauthorized();
	}

	return Results.Ok(tokenService.CreateAccessToken(principal));
});

var api = app.MapGroup("/api").RequireAuthorization();
api.MapGet("/agents", async (ControlPlaneStateService state, CancellationToken cancellationToken) =>
	Results.Ok(await state.GetAgentsAsync(cancellationToken)));
api.MapGet("/agents/{agentId}/config", async (
	string agentId,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var config = await identity.GetAgentConfigAsync(agentId, cancellationToken);
	return config is null ? Results.NotFound() : Results.Ok(config);
});
api.MapPost("/agents/{agentId}/config", async (
	string agentId,
	[FromBody] AgentRuntimeConfigUpdateRequest request,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var result = await identity.UpdateAgentRuntimeConfigAsync(
		agentId,
		new ControlPlaneAgentRuntimeConfigUpdate(
			request.Engine,
			request.Model,
			request.ReasoningEffort,
			request.BotRuntimeImage,
			request.AllowedPermissions ?? [],
			request.AllowedAgentTools ?? [],
			request.AllowedChannels ?? [],
			request.DefaultTargetJid,
			request.AllowCrossChannelResponses),
		cancellationToken);

	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapPost("/agents/{agentId}/access-key", async (
	string agentId,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var result = await identity.IssueAgentAccessKeyAsync(agentId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapPost("/agents/{agentId}/access-key/revoke", async (
	string agentId,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var result = await identity.RevokeAgentAccessKeyAsync(agentId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapPost("/admin/bootstrap-token/rotate", async (
	ClaimsPrincipal user,
	[FromBody] RotateAdminBootstrapTokenRequest request,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var subject = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
	if (string.IsNullOrWhiteSpace(subject))
	{
		return Results.Unauthorized();
	}

	var result = await identity.RotateAdminBootstrapTokenAsync(subject, request.NewBootstrapToken, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapGet("/admin/me", async (
	ClaimsPrincipal user,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var subject = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
	if (string.IsNullOrWhiteSpace(subject))
	{
		return Results.Unauthorized();
	}

	var profile = await identity.GetOperatorProfileAsync(subject, cancellationToken);
	return profile is null ? Results.NotFound() : Results.Ok(profile);
});
api.MapGet("/sessions", async (ControlPlaneStateService state, CancellationToken cancellationToken) =>
	Results.Ok(await state.GetSessionsAsync(cancellationToken)));
api.MapGet("/sessions/{groupFolder}/chat", async (
	string groupFolder,
	[FromQuery] int? limit,
	RuntimeSessionChatService chatService,
	CancellationToken cancellationToken) =>
{
	var snapshot = await chatService.GetChatAsync(groupFolder, limit ?? 100, cancellationToken);
	return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
});
api.MapGet("/tasks", async (ControlPlaneStateService state, CancellationToken cancellationToken) =>
	Results.Ok(await state.GetTasksAsync(cancellationToken)));
api.MapGet("/channels", async (ControlPlaneStateService state, CancellationToken cancellationToken) =>
	Results.Ok(await state.GetChannelsAsync(cancellationToken)));
api.MapGet("/channel-endpoints", async (ControlPlaneRoutingService routing, CancellationToken cancellationToken) =>
	Results.Ok(await routing.GetChannelEndpointsAsync(cancellationToken)));
api.MapGet("/channel-endpoints/{endpointId}", async (
	string endpointId,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var endpoint = await routing.GetChannelEndpointAsync(endpointId, cancellationToken);
	return endpoint is null ? Results.NotFound() : Results.Ok(endpoint);
});
api.MapPost("/channel-endpoints/{endpointId}", async (
	string endpointId,
	[FromBody] ChannelEndpointUpsertRequest request,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var result = await routing.UpsertChannelEndpointAsync(
		endpointId,
		new ControlPlaneChannelEndpointUpsert(
			request.ChannelId,
			request.DisplayName,
			request.AccountId,
			request.Enabled,
			request.Settings,
			request.SecretValues),
		cancellationToken);

	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapDelete("/channel-endpoints/{endpointId}", async (
	string endpointId,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var result = await routing.DeleteChannelEndpointAsync(endpointId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapGet("/route-bindings", async (ControlPlaneRoutingService routing, CancellationToken cancellationToken) =>
	Results.Ok(await routing.GetRouteBindingsAsync(cancellationToken)));
api.MapPost("/route-bindings/{bindingId}", async (
	string bindingId,
	[FromBody] RouteBindingUpsertRequest request,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var result = await routing.UpsertRouteBindingAsync(
		bindingId,
		new RouteBinding(
			BindingId: bindingId,
			AgentId: request.AgentId,
			ChannelId: request.ChannelId,
			InstanceId: request.InstanceId,
			ChatJid: request.ChatJid,
			Priority: request.Priority,
			Enabled: request.Enabled,
			CreatedAt: default,
			UpdatedAt: default),
		cancellationToken);

	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapDelete("/route-bindings/{bindingId}", async (
	string bindingId,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var result = await routing.DeleteRouteBindingAsync(bindingId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapGet("/agent-links", async (ControlPlaneRoutingService routing, CancellationToken cancellationToken) =>
	Results.Ok(await routing.GetAgentLinkPoliciesAsync(cancellationToken)));
api.MapPost("/agent-links/{sourceAgentId}/{targetAgentId}", async (
	string sourceAgentId,
	string targetAgentId,
	[FromBody] AgentLinkPolicyUpsertRequest request,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var result = await routing.UpsertAgentLinkPolicyAsync(
		new AgentLinkPolicy(
			SourceAgentId: sourceAgentId,
			TargetAgentId: targetAgentId,
			AllowMessages: request.AllowMessages,
			AllowExternalDelivery: request.AllowExternalDelivery,
			AllowedChannelIds: request.AllowedChannelIds,
			CreatedAt: default,
			UpdatedAt: default),
		cancellationToken);

	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapDelete("/agent-links/{sourceAgentId}/{targetAgentId}", async (
	string sourceAgentId,
	string targetAgentId,
	ControlPlaneRoutingService routing,
	CancellationToken cancellationToken) =>
{
	var result = await routing.DeleteAgentLinkPolicyAsync(sourceAgentId, targetAgentId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapGet("/runtime", async (ControlPlaneStateService state, CancellationToken cancellationToken) =>
	Results.Ok(await state.GetRuntimeAsync(cancellationToken)));
api.MapGet("/health", async (ControlPlaneStateService state, CancellationToken cancellationToken) =>
	Results.Ok(await state.GetHealthAsync(cancellationToken)));
api.MapPost("/sessions/{groupFolder}/reset", async (
	string groupFolder,
	ControlPlaneMutationService mutation,
	CancellationToken cancellationToken) =>
{
	var result = await mutation.ResetSessionAsync(groupFolder, cancellationToken);
	return result.Success
		? Results.Ok(result)
		: Results.BadRequest(result);
});
api.MapPost("/sessions/{groupFolder}/chat", async (
	string groupFolder,
	[FromBody] SessionChatTurnRequest request,
	RuntimeSessionChatService chatService,
	CancellationToken cancellationToken) =>
{
	try
	{
		var result = await chatService.SendChatAsync(groupFolder, request.Message, request.StartNewSession, cancellationToken);
		return result is null ? Results.NotFound() : Results.Ok(result);
	}
	catch (InvalidOperationException ex)
	{
		return Results.BadRequest(new { message = ex.Message });
	}
});
api.MapPost("/sessions/{groupFolder}/chat/stream", async (
	string groupFolder,
	[FromBody] SessionChatTurnRequest request,
	RuntimeSessionChatService chatService,
	HttpResponse response,
	CancellationToken cancellationToken) =>
{
	try
	{
		response.ContentType = "application/x-ndjson";
		var result = await chatService.StreamChatAsync(
			groupFolder,
			request.Message,
			request.StartNewSession,
			async streamEvent =>
			{
				await WriteNdjsonAsync(response, new SessionChatStreamEnvelope("event", streamEvent, null), cancellationToken);
			},
			cancellationToken);

		if (result is null)
		{
			response.StatusCode = StatusCodes.Status404NotFound;
			return;
		}

		await WriteNdjsonAsync(response, new SessionChatStreamEnvelope("result", null, result), cancellationToken);
	}
	catch (InvalidOperationException ex)
	{
		response.StatusCode = StatusCodes.Status400BadRequest;
		await response.WriteAsJsonAsync(new { message = ex.Message }, cancellationToken);
	}
});
api.MapPost("/tasks/{taskId}/pause", async (
	string taskId,
	ControlPlaneMutationService mutation,
	CancellationToken cancellationToken) =>
{
	var result = await mutation.SetTaskStatusAsync(taskId, "paused", cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapPost("/tasks/{taskId}/resume", async (
	string taskId,
	ControlPlaneMutationService mutation,
	CancellationToken cancellationToken) =>
{
	var result = await mutation.SetTaskStatusAsync(taskId, "active", cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});
api.MapPost("/tasks/{taskId}/cancel", async (
	string taskId,
	ControlPlaneMutationService mutation,
	CancellationToken cancellationToken) =>
{
	var result = await mutation.CancelTaskAsync(taskId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});

app.MapGet("/agent-api/agents/{agentId}/config", async (
	string agentId,
	HttpRequest request,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var principal = await identity.AuthenticateAgentAsync(agentId, request.Headers["X-Netbot-Agent-Key"], cancellationToken);
	if (principal is null)
	{
		return Results.Unauthorized();
	}

	var config = await identity.GetAgentConfigAsync(agentId, cancellationToken);
	return config is null ? Results.NotFound() : Results.Ok(config);
});

app.MapPost("/agent-api/agents/{agentId}/heartbeat", async (
	string agentId,
	HttpRequest request,
	[FromBody] AgentHeartbeatRequest heartbeat,
	ControlAuthConfiguration authConfiguration,
	ControlPlaneIdentityService identity,
	CancellationToken cancellationToken) =>
{
	var principal = await identity.AuthenticateAgentAsync(agentId, request.Headers["X-Netbot-Agent-Key"], cancellationToken);
	if (principal is null && !IsInternalHeartbeatRequestAuthorized(request, authConfiguration))
	{
		return Results.Unauthorized();
	}

	var result = await identity.RecordHeartbeatAsync(agentId, heartbeat.Status, heartbeat.Details, heartbeat.RuntimeSessionId, cancellationToken);
	return result.NotFound
		? Results.NotFound(result)
		: result.Success
			? Results.Ok(result)
			: Results.BadRequest(result);
});

	static bool IsInternalHeartbeatRequestAuthorized(HttpRequest request, ControlAuthConfiguration authConfiguration)
	{
		var providedToken = request.Headers["X-Netbot-Control-Bootstrap-Token"].ToString().Trim();
		if (string.IsNullOrWhiteSpace(providedToken) || string.IsNullOrWhiteSpace(authConfiguration.BootstrapToken))
		{
			return false;
		}

		var providedBytes = Encoding.UTF8.GetBytes(providedToken);
		var expectedBytes = Encoding.UTF8.GetBytes(authConfiguration.BootstrapToken);
		return providedBytes.Length == expectedBytes.Length
			&& CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
	}

	static async Task WriteNdjsonAsync<T>(HttpResponse response, T payload, CancellationToken cancellationToken)
	{
		await response.WriteAsync(JsonSerializer.Serialize(payload) + "\n", cancellationToken);
		await response.Body.FlushAsync(cancellationToken);
	}

app.MapControllers();
app.Run();

internal sealed record TokenExchangeRequest(string BootstrapToken);
internal sealed record BootstrapAdminRequest(string InstallToken, string? DisplayName, string? BootstrapToken);
internal sealed record AgentHeartbeatRequest(string Status, string? Details, string? RuntimeSessionId);
internal sealed record SessionChatStreamEnvelope(string Kind, AgentSessionChatEvent? Event, AgentSessionChatTurnResult? Result);
internal sealed record RotateAdminBootstrapTokenRequest(string? NewBootstrapToken);
internal sealed record SessionChatTurnRequest(string Message, bool StartNewSession);
internal sealed record AgentRuntimeConfigUpdateRequest(
	string? Engine,
	string? Model,
	string? ReasoningEffort,
	string? BotRuntimeImage,
	IReadOnlyList<string>? AllowedPermissions,
	IReadOnlyList<string>? AllowedAgentTools,
	IReadOnlyList<string>? AllowedChannels,
	string? DefaultTargetJid,
	bool AllowCrossChannelResponses);
internal sealed record ChannelEndpointUpsertRequest(
	string ChannelId,
	string DisplayName,
	string? AccountId,
	bool Enabled,
	IReadOnlyDictionary<string, string>? Settings,
	IReadOnlyDictionary<string, string>? SecretValues);
internal sealed record RouteBindingUpsertRequest(
	string AgentId,
	string? ChannelId,
	string? InstanceId,
	string? ChatJid,
	int Priority,
	bool Enabled);
internal sealed record AgentLinkPolicyUpsertRequest(
	bool AllowMessages,
	bool AllowExternalDelivery,
	IReadOnlyList<string>? AllowedChannelIds);

public partial class Program;
