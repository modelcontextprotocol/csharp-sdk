---
title: MCP Apps
author: mikekistler
description: How to use the MCP Apps extension to deliver interactive UIs from MCP servers.
uid: apps
---

# MCP Apps

[MCP Apps] is an extension to the Model Context Protocol that enables MCP servers to deliver interactive user interfaces — dashboards, forms, visualizations, and more — directly inside conversational AI clients.

[MCP Apps]: https://modelcontextprotocol.io/extensions/apps/overview

> [!IMPORTANT]
> MCP Apps support is experimental. All types are marked with `[Experimental("MCPEXP003")]` and require suppressing that diagnostic to use.

## Installation

MCP Apps is provided in the `ModelContextProtocol.Extensions.Apps` package, which layers on top of the core SDK:

```shell
dotnet add package ModelContextProtocol.Extensions.Apps
```

## Overview

The MCP Apps extension introduces the concept of **UI resources** — HTML pages served by the MCP server that a client can display alongside the conversation. Tools can be associated with a UI resource so the client knows which interface to show when a tool is called.

The key concepts are:

- **UI capability negotiation** — Client and server declare support via `extensions["io.modelcontextprotocol/ui"]`
- **UI resources** — HTML content served with the MIME type `text/html;profile=mcp-app`
- **Tool UI metadata** — Tools declare their associated UI resource in `_meta.ui`

### JSON property matching

`McpApps.SerializerOptions` matches extension-defined property names case-sensitively, using `McpJsonUtilities.ProtocolOptions` together with the Apps source-generated metadata. For example, `resourceUri` and `mimeTypes` bind their respective properties, while `ResourceUri` and `MimeTypes` are ignored. When both spellings occur, the canonical spelling is used regardless of their order. This agrees with `McpApps.GetUiCapability`.

This changes the behavior of applications that previously deserialized alternate-cased JSON through the Apps preset. Correctly cased JSON, serialization output, and strongly typed C# usage are unchanged. `McpJsonUtilities.DefaultOptions` continues to match user-defined data case-insensitively, and callers can still supply their own serializer options.

## Associating tools with UI resources

### Using the builder extension (recommended)

The simplest approach is to apply `[McpAppUi]` attributes to your tool methods and call `WithMcpApps()` on the server builder:

```csharp
[McpServerToolType]
public class WeatherTools
{
    [McpServerTool, Description("Get current weather for a location")]
    [McpAppUi(ResourceUri = "ui://weather/view.html")]
    public static string GetWeather(string location) => $"Weather for {location}";

    [McpServerTool, Description("Get forecast (model-only tool)")]
    [McpAppUi(ResourceUri = "ui://weather/forecast.html", Visibility = [McpUiToolVisibility.Model])]
    public static string GetForecast(string location) => $"Forecast for {location}";
}
```

```csharp
builder.Services.AddMcpServer()
    .WithTools<WeatherTools>()
    .WithMcpApps();
```

The `WithMcpApps()` call registers a post-configuration step that processes all registered tools and applies `[McpAppUi]` attribute metadata to their `_meta.ui` field automatically.

### Using the attribute with manual processing

If you create tools manually (without `WithMcpApps()`), you can still use the attribute and process tools explicitly:

```csharp
var tools = new[]
{
    McpServerTool.Create(typeof(WeatherTools).GetMethod(nameof(WeatherTools.GetWeather))!),
    McpServerTool.Create(typeof(WeatherTools).GetMethod(nameof(WeatherTools.GetForecast))!),
};

McpApps.ApplyAppUiAttributes(tools);
```

### Using the programmatic API

For full control, use `McpApps.SetAppUi` to set UI metadata directly:

```csharp
var tool = McpServerTool.Create((string location) => $"Weather for {location}");

McpApps.SetAppUi(tool, new McpUiToolMeta
{
    ResourceUri = "ui://weather/view.html",
    Visibility = [McpUiToolVisibility.Model, McpUiToolVisibility.App],
});
```

## Checking client capabilities

During a session, you can check whether the connected client supports MCP Apps:

```csharp
[McpServerTool, Description("Get weather")]
[McpAppUi(ResourceUri = "ui://weather/view.html")]
public static string GetWeather(McpServer server, string location)
{
    var uiCapability = McpApps.GetUiCapability(server.ClientCapabilities);
    if (uiCapability is not null)
    {
        // Client supports MCP Apps — the UI will be displayed
    }

    return $"Weather for {location}";
}
```

## Tool visibility

The `Visibility` property controls which principals can invoke the tool:

| Value                       | Meaning                                            |
|-----------------------------|----------------------------------------------------|
| `McpUiToolVisibility.Model` | Only the LLM can call this tool                    |
| `McpUiToolVisibility.App`   | Only the app UI can call this tool                 |
| Both (or null/empty)        | Both the model and app can call the tool (default) |

## UI resources

UI resources are HTML pages registered with the MCP server using the `ui://` URI scheme and the `text/html;profile=mcp-app` MIME type. The `McpUiResourceMeta` type provides metadata for these resources, including:

- **CSP (Content Security Policy)** — Controls allowed origins for network requests and resource loads
- **Permissions** — Sandbox permissions (scripts, forms, popups, etc.)
- **Domain** — Dedicated origin for OAuth flows and CORS
- **PrefersBorder** — Whether the host should render a visual border

## App-only tools

Tools with `Visibility = [McpUiToolVisibility.App]` are not visible to the LLM — they are intended only for use by the app UI.
This is useful for tools that serve UI interaction (button handlers, form submissions) without cluttering the model's tool list:

```csharp
[McpServerTool, Description("Submit the weather form")]
[McpAppUi(ResourceUri = "ui://weather/view.html", Visibility = [McpUiToolVisibility.App])]
public static string SubmitWeatherForm(string city) => GetWeatherHtml(city);
```

## Graceful degradation

Not all clients support MCP Apps. Use `GetUiCapability` to detect support and return text-only content as a fallback:

```csharp
[McpServerTool, Description("Get weather")]
[McpAppUi(ResourceUri = "ui://weather/view.html")]
public static string GetWeather(McpServer server, string location)
{
    var uiCapability = McpApps.GetUiCapability(server.ClientCapabilities);
    if (uiCapability is null)
    {
        // Client doesn't support MCP Apps — return plain text
        return $"Current weather for {location}: 72°F, sunny";
    }

    // Client supports MCP Apps — the UI resource will be displayed
    return $"Weather data for {location} loaded into UI";
}
```

## App-rendered elicitations

MCP Apps can render standard form-mode `elicitation/create` requests. In
protocol revision `2026-07-28`, these requests are delivered through the
multi-round-trip request (MRTR) flow: the server returns an
`InputRequiredResult`, the client resolves its `inputRequests`, and then retries
the original operation with `inputResponses` and any `requestState`. This uses
the existing `io.modelcontextprotocol/ui` extension; it does not define another
extension or a separate result type.

Call `WithMcpApps()` to advertise
`extensions["io.modelcontextprotocol/ui"].elicitation` from the server. A host
advertises the matching setting, the MCP Apps HTML MIME type, and the core form
elicitation capability:

```csharp
var clientCapabilities = new ClientCapabilities();
McpAppElicitation.AddClientCapabilities(clientCapabilities);
```

An absent `McpUiClientCapabilities.Elicitation` or
`McpUiServerCapabilities.Elicitation` is omitted from JSON rather than written as
`null`. A present capability is serialized as `elicitation: {}`.

On the server, associate a form elicitation with a canonical absolute lowercase
`ui://` resource URI (with a nonempty authority and no silent URI rewriting)
only when the requesting client advertised all three client-side settings:
core form elicitation (`elicitation.form` or the backwards-compatible empty
`elicitation: {}` capability, not URL-only `elicitation.url`), the MCP Apps HTML
MIME type, and `io.modelcontextprotocol/ui.elicitation`. The `RequestContext`
overload uses the request-scoped capabilities required by `2026-07-28` and falls
back to initialized session capabilities on older protocol revisions:

```csharp
var elicitation = new ElicitRequestParams
{
    Message = "Choose a delivery window",
    RequestedSchema = new ElicitRequestParams.RequestSchema
    {
        Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
        {
            ["window"] = new ElicitRequestParams.TitledSingleSelectEnumSchema
            {
                OneOf =
                [
                    new() { Const = "morning", Title = "Morning" },
                    new() { Const = "afternoon", Title = "Afternoon" },
                ],
            },
        },
        Required = ["window"],
    },
};

McpAppElicitation.SetAppUiIfSupported(
    elicitation,
    requestContext,
    "ui://delivery/choose-window.html");

throw new InputRequiredException(
    inputRequests: new Dictionary<string, InputRequest>
    {
        ["delivery-window"] = InputRequest.ForElicitation(elicitation),
    },
    requestState: "schedule-delivery:v1");
```

This adds `_meta.ui.resourceUri` without changing the core elicitation request.
Unsupported clients receive the same request without UI metadata and can render
their native form.

The host forwards the embedded request to the selected app, validates the
app's standard `ElicitResult` against the original request, and only then
places the normalized result in the MRTR response:

```csharp
ElicitResult appResult =
    await appBridge.ElicitAsync(elicitation, cancellationToken);

var validation =
    McpAppElicitation.ValidateResult(elicitation, appResult);

if (validation.ValidatedResult is not { } validatedResult)
{
    // Errors contain schema paths and value-free messages suitable for diagnostics.
    throw new InvalidOperationException(
        string.Join("; ", validation.Errors.Select(
            error => $"{error.Path}: {error.Message}")));
}

var inputResponses = new Dictionary<string, InputResponse>
{
    ["delivery-window"] = InputResponse.FromElicitResult(validatedResult),
};

// Retry the original operation with inputResponses and
// requestState: "schedule-delivery:v1".
```

Only accepted results are schema-validated. Decline and cancel remain valid
standard outcomes; `ValidatedResult` preserves `Action` and `Meta` and omits any
`Content`. Missing fields with schema defaults are populated in
`ValidatedResult`; submitted values are never coerced.

## Display modes

The MCP Apps spec defines display modes (`inline`, `fullscreen`, `pip`) that control how the host renders the UI. Display mode is negotiated between the client and server during capability exchange and is not set per-tool — it depends on the host implementation.

## Host theming

Hosts pass standardized CSS custom properties (for example, `--color-background-primary`, `--color-text-primary`) to app iframes. Your HTML can reference these variables to automatically match the host's theme without any server-side configuration.

See the [MCP Apps specification](https://github.com/modelcontextprotocol/ext-apps/blob/main/specification/draft/apps.mdx) for the full list of CSS variables.

## Single-file HTML bundling

The default Content Security Policy restricts external script and style loads. For production apps, bundle all JavaScript and CSS into a single HTML file using tools like [vite-plugin-singlefile](https://github.com/richardtallent/vite-plugin-singlefile). For simple apps, inline `<script>` and `<style>` tags work directly.

## Constants

The <xref:ModelContextProtocol.Extensions.Apps.McpApps> class provides constants for protocol values:

| Constant               | Value                        | Usage                                     |
|------------------------|------------------------------|-------------------------------------------|
| `McpApps.HtmlMimeType` | `text/html;profile=mcp-app`  | MIME type for UI resources                |
| `McpApps.ExtensionId`  | `io.modelcontextprotocol/ui` | Key in `extensions` capability dictionary |

## Serialization

MCP Apps types use source-generated JSON serialization for Native AOT compatibility. Use `McpApps.SerializerOptions` when serializing extension types:

```csharp
var json = JsonSerializer.Serialize(toolMeta, McpApps.SerializerOptions);
var deserialized = JsonSerializer.Deserialize<McpUiToolMeta>(json, McpApps.SerializerOptions);
```

App-rendered elicitation is defined by the [MCP Apps extension draft](https://github.com/modelcontextprotocol/ext-apps/pull/733). It uses existing core elicitation and capability extension points and requires no core protocol change.
