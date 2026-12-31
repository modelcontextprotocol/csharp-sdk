using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Tests.Protocol;

/// <summary>
/// Serialization and deserialization tests for SEP-2663 task protocol types.
/// </summary>
public static class TaskSerializationTests
{
    #region CreateTaskResult

    [Fact]
    public static void CreateTaskResult_SerializationRoundTrip_PreservesAllProperties()
    {
        var original = new CreateTaskResult
        {
            TaskId = "task-123",
            Status = McpTaskStatus.Working,
            StatusMessage = "Processing...",
            CreatedAt = new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero),
            LastUpdatedAt = new DateTimeOffset(2025, 6, 1, 12, 5, 0, TimeSpan.Zero),
            TimeToLive = TimeSpan.FromHours(1),
            PollIntervalMs = 5000,
            ResultType = "task",
            Meta = new JsonObject { ["key"] = "value" }
        };

        string json = JsonSerializer.Serialize(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<CreateTaskResult>(json, McpTasksJsonContext.Default.Options);

        Assert.NotNull(deserialized);
        Assert.Equal("task-123", deserialized.TaskId);
        Assert.Equal(McpTaskStatus.Working, deserialized.Status);
        Assert.Equal("Processing...", deserialized.StatusMessage);
        Assert.Equal(original.CreatedAt, deserialized.CreatedAt);
        Assert.Equal(original.LastUpdatedAt, deserialized.LastUpdatedAt);
        Assert.Equal(TimeSpan.FromHours(1), deserialized.TimeToLive);
        Assert.Equal(5000, deserialized.PollIntervalMs);
        Assert.Equal("task", deserialized.ResultType);
        Assert.NotNull(deserialized.Meta);
        Assert.Equal("value", (string)deserialized.Meta["key"]!);
    }

    [Theory]
    [InlineData(JsonIgnoreCondition.Never, null)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull, null)]
    [InlineData(JsonIgnoreCondition.Never, 12345)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull, 12345)]
    public static void CreateTaskResult_TimeToLive_RoundTrips(JsonIgnoreCondition ignoreCondition, int? milliseconds)
    {
        JsonSerializerOptions options = new(McpTasksJsonContext.Default.Options) { DefaultIgnoreCondition = ignoreCondition };
        var original = new CreateTaskResult
        {
            TaskId = "t1",
            Status = McpTaskStatus.Working,
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            TimeToLive = milliseconds is null ? null : TimeSpan.FromMilliseconds(milliseconds.Value),
        };

        string json = JsonSerializer.Serialize(original, options);
        AssertTimeToLive(json, milliseconds);
        var deserialized = JsonSerializer.Deserialize<CreateTaskResult>(json, options);
        Assert.NotNull(deserialized);
        Assert.Equal(original.TimeToLive, deserialized.TimeToLive);
    }

    [Fact]
    public static void CreateTaskResult_UsesCorrectWireFieldNames()
    {
        var result = new CreateTaskResult
        {
            TaskId = "t1",
            Status = McpTaskStatus.Working,
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            TimeToLive = TimeSpan.FromMinutes(1),
            PollIntervalMs = 1000,
            ResultType = "task",
        };

        string json = JsonSerializer.Serialize(result, McpTasksJsonContext.Default.Options);

        // Must use camelCase wire names
        Assert.Contains("\"ttlMs\":", json);
        Assert.Contains("\"pollIntervalMs\":", json);
        Assert.Contains("\"taskId\":", json);
        Assert.Contains("\"resultType\":\"task\"", json);

        // Must NOT contain legacy field names
        Assert.DoesNotContain("\"ttl\":", json);
        Assert.DoesNotContain("\"pollInterval\":", json);
    }

    [Fact]
    public static void CreateTaskResult_ResultType_SerializesAsTask()
    {
        var result = new CreateTaskResult
        {
            TaskId = "t1",
            Status = McpTaskStatus.Working,
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ResultType = "task",
        };

        string json = JsonSerializer.Serialize(result, McpTasksJsonContext.Default.Options);
        var node = JsonNode.Parse(json)!;

        Assert.Equal("task", (string)node["resultType"]!);
    }

    #endregion

    [Theory]
    [InlineData(typeof(UpdateTaskResult))]
    [InlineData(typeof(CancelTaskResult))]
    public static void TaskAcknowledgement_SerializesExplicitCompleteResultType(Type resultType)
    {
        var result = (Result)Activator.CreateInstance(resultType)!;

        var json = JsonSerializer.SerializeToNode(result, resultType, McpTasksJsonContext.Default.Options)!;

        Assert.Equal("complete", (string)json["resultType"]!);
    }

    #region GetTaskResult Subtypes

    [Theory]
    [InlineData(JsonIgnoreCondition.Never, null)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull, null)]
    [InlineData(JsonIgnoreCondition.Never, 12345)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull, 12345)]
    public static void GetTaskResult_TimeToLive_RoundTrips(JsonIgnoreCondition ignoreCondition, int? milliseconds)
    {
        JsonSerializerOptions options = new(McpTasksJsonContext.Default.Options) { DefaultIgnoreCondition = ignoreCondition };
        var original = new WorkingTaskResult
        {
            TaskId = "w1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            TimeToLive = milliseconds is null ? null : TimeSpan.FromMilliseconds(milliseconds.Value),
        };

        foreach (string json in new[] { JsonSerializer.Serialize<GetTaskResult>(original, options), JsonSerializer.Serialize(original, options) })
        {
            AssertTimeToLive(json, milliseconds);
            var deserialized = Assert.IsType<WorkingTaskResult>(JsonSerializer.Deserialize<GetTaskResult>(json, options));
            Assert.Equal(original.TimeToLive, deserialized.TimeToLive);
            Assert.Equal(original.TimeToLive, JsonSerializer.Deserialize<WorkingTaskResult>(json, options)!.TimeToLive);
        }
    }

    public static IEnumerable<object[]> OutOfRangeOrFractionalTtls() =>
    [
        ["9999999999999999", TimeSpan.MaxValue],
        ["-9999999999999999", TimeSpan.MinValue],
        ["1.5", TimeSpan.FromTicks((long)(1.5 * TimeSpan.TicksPerMillisecond))],
    ];

    [Theory]
    [MemberData(nameof(OutOfRangeOrFractionalTtls))]
    public static void GetTaskResult_DeserializesOutOfRangeOrFractionalTtl_LikeTheTtlConverter(string ttlMs, TimeSpan expected)
    {
        string json = $$"""{"taskId":"t","status":"working","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z","ttlMs":{{ttlMs}}}""";

        var result = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);

        Assert.Equal(expected, Assert.IsType<WorkingTaskResult>(result).TimeToLive);
    }

    [Fact]
    public static void GetTaskResult_Working_RoundTrip()
    {
        var original = new WorkingTaskResult
        {
            TaskId = "w1",
            CreatedAt = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            LastUpdatedAt = new DateTimeOffset(2025, 1, 1, 0, 1, 0, TimeSpan.Zero),
            StatusMessage = "In progress",
            PollIntervalMs = 2000,
        };

        string json = JsonSerializer.Serialize<GetTaskResult>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);

        var working = Assert.IsType<WorkingTaskResult>(deserialized);
        Assert.Equal("w1", working.TaskId);
        Assert.Equal(McpTaskStatus.Working, working.Status);
        Assert.Equal("In progress", working.StatusMessage);
        Assert.Equal(2000, working.PollIntervalMs);
    }

    [Fact]
    public static void GetTaskResult_Completed_RoundTrip_IncludesResult()
    {
        var resultPayload = JsonElement.Parse("""{"content":[{"type":"text","text":"done"}]}""");
        var original = new CompletedTaskResult
        {
            TaskId = "c1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            Result = resultPayload,
        };

        string json = JsonSerializer.Serialize<GetTaskResult>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);

        var completed = Assert.IsType<CompletedTaskResult>(deserialized);
        Assert.Equal("c1", completed.TaskId);
        Assert.Equal(McpTaskStatus.Completed, completed.Status);
        Assert.Equal(JsonValueKind.Object, completed.Result.ValueKind);
    }

    [Fact]
    public static void GetTaskResult_Failed_RoundTrip_IncludesError()
    {
        var errorPayload = JsonElement.Parse("""{"code":-32000,"message":"internal error"}""");
        var original = new FailedTaskResult
        {
            TaskId = "f1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            Error = errorPayload,
        };

        string json = JsonSerializer.Serialize<GetTaskResult>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);

        var failed = Assert.IsType<FailedTaskResult>(deserialized);
        Assert.Equal("f1", failed.TaskId);
        Assert.Equal(McpTaskStatus.Failed, failed.Status);
        Assert.Equal(-32000, failed.Error.GetProperty("code").GetInt32());
    }

    [Fact]
    public static void GetTaskResult_Cancelled_RoundTrip()
    {
        var original = new CancelledTaskResult
        {
            TaskId = "x1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            StatusMessage = "User cancelled",
        };

        string json = JsonSerializer.Serialize<GetTaskResult>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);

        var cancelled = Assert.IsType<CancelledTaskResult>(deserialized);
        Assert.Equal("x1", cancelled.TaskId);
        Assert.Equal(McpTaskStatus.Cancelled, cancelled.Status);
        Assert.Equal("User cancelled", cancelled.StatusMessage);
    }

    [Fact]
    public static void GetTaskResult_InputRequired_RoundTrip_IncludesInputRequests()
    {
        var inputRequests = new Dictionary<string, InputRequest>
        {
            ["req-1"] = new InputRequest
            {
                Method = "elicitation/create",
                Params = JsonElement.Parse("""{"message":"Confirm?"}"""),
            }
        };
        var original = new InputRequiredTaskResult
        {
            TaskId = "i1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            InputRequests = inputRequests,
        };

        string json = JsonSerializer.Serialize<GetTaskResult>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);

        var inputRequired = Assert.IsType<InputRequiredTaskResult>(deserialized);
        Assert.Equal("i1", inputRequired.TaskId);
        Assert.Equal(McpTaskStatus.InputRequired, inputRequired.Status);
        Assert.NotNull(inputRequired.InputRequests);
        Assert.Single(inputRequired.InputRequests);
        Assert.True(inputRequired.InputRequests.ContainsKey("req-1"));
    }

    [Fact]
    public static void GetTaskResult_Converter_DispatchesToCorrectSubtypeByStatus()
    {
        var statuses = new (string status, Type expectedType)[]
        {
            ("working", typeof(WorkingTaskResult)),
            ("completed", typeof(CompletedTaskResult)),
            ("failed", typeof(FailedTaskResult)),
            ("cancelled", typeof(CancelledTaskResult)),
            ("input_required", typeof(InputRequiredTaskResult)),
        };

        foreach (var (status, expectedType) in statuses)
        {
            var json = status switch
            {
                "completed" => """{"taskId":"t","status":"completed","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z","result":{}}""",
                "failed" => """{"taskId":"t","status":"failed","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z","error":{}}""",
                "input_required" => """{"taskId":"t","status":"input_required","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z","inputRequests":{}}""",
                _ => $$$"""{"taskId":"t","status":"{{{status}}}","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""",
            };

            var result = JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options);
            Assert.NotNull(result);
            Assert.IsType(expectedType, result);
        }
    }

    [Fact]
    public static void GetTaskResult_MissingTaskId_ThrowsJsonException()
    {
        var json = """{"status":"working","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options));
    }

    [Fact]
    public static void GetTaskResult_MissingStatus_ThrowsJsonException()
    {
        var json = """{"taskId":"t","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options));
    }

    [Fact]
    public static void GetTaskResult_UnknownStatus_ThrowsJsonException()
    {
        var json = """{"taskId":"t","status":"exploded","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options));
    }

    [Fact]
    public static void GetTaskResult_CompletedMissingResult_ThrowsJsonException()
    {
        var json = """{"taskId":"t","status":"completed","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options));
    }

    [Fact]
    public static void GetTaskResult_FailedMissingError_ThrowsJsonException()
    {
        var json = """{"taskId":"t","status":"failed","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options));
    }

    [Fact]
    public static void GetTaskResult_InputRequiredMissingInputRequests_ThrowsJsonException()
    {
        var json = """{"taskId":"t","status":"input_required","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GetTaskResult>(json, McpTasksJsonContext.Default.Options));
    }

    [Theory]
    [InlineData(typeof(WorkingTaskResult))]
    [InlineData(typeof(CompletedTaskResult))]
    [InlineData(typeof(FailedTaskResult))]
    [InlineData(typeof(CancelledTaskResult))]
    [InlineData(typeof(InputRequiredTaskResult))]
    public static void GetTaskResult_WireResultType_IsComplete_WhenSet(Type subType)
    {
        // SEP-2663: standard task responses (tasks/get, tasks/update, tasks/cancel) use resultType="complete".
        var created = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        GetTaskResult value = subType switch
        {
            Type t when t == typeof(WorkingTaskResult) => new WorkingTaskResult { TaskId = "t", CreatedAt = created, LastUpdatedAt = created, ResultType = "complete" },
            Type t when t == typeof(CompletedTaskResult) => new CompletedTaskResult { TaskId = "t", CreatedAt = created, LastUpdatedAt = created, Result = JsonElement.Parse("""{"ok":true}"""), ResultType = "complete" },
            Type t when t == typeof(FailedTaskResult) => new FailedTaskResult { TaskId = "t", CreatedAt = created, LastUpdatedAt = created, Error = JsonElement.Parse("""{"code":-32603,"message":"boom"}"""), ResultType = "complete" },
            Type t when t == typeof(CancelledTaskResult) => new CancelledTaskResult { TaskId = "t", CreatedAt = created, LastUpdatedAt = created, ResultType = "complete" },
            Type t when t == typeof(InputRequiredTaskResult) => new InputRequiredTaskResult
            {
                TaskId = "t",
                CreatedAt = created,
                LastUpdatedAt = created,
                ResultType = "complete",
                InputRequests = new Dictionary<string, InputRequest>
                {
                    ["k"] = new InputRequest
                    {
                        Method = "test/method",
                        Params = JsonSerializer.SerializeToElement("ask", McpTasksJsonContext.Default.Options),
                    },
                },
            },
            _ => throw new InvalidOperationException()
        };

        string json = JsonSerializer.Serialize(value, McpTasksJsonContext.Default.Options);
        var node = JsonNode.Parse(json)!;

        Assert.Equal("complete", (string?)node["resultType"]);
    }

    #endregion

    #region McpTaskStatus Enum

    [Theory]
    [InlineData(McpTaskStatus.Working, "working")]
    [InlineData(McpTaskStatus.InputRequired, "input_required")]
    [InlineData(McpTaskStatus.Completed, "completed")]
    [InlineData(McpTaskStatus.Cancelled, "cancelled")]
    [InlineData(McpTaskStatus.Failed, "failed")]
    public static void McpTaskStatus_SerializesAsSnakeCase(McpTaskStatus status, string expectedWireValue)
    {
        string json = JsonSerializer.Serialize(status, McpTasksJsonContext.Default.Options);
        Assert.Equal($"\"{expectedWireValue}\"", json);

        var deserialized = JsonSerializer.Deserialize<McpTaskStatus>(json, McpTasksJsonContext.Default.Options);
        Assert.Equal(status, deserialized);
    }

    #endregion

    #region TaskStatusNotificationParams

    [Theory]
    [InlineData(JsonIgnoreCondition.Never, null)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull, null)]
    [InlineData(JsonIgnoreCondition.Never, 12345)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull, 12345)]
    public static void TaskStatusNotificationParams_TimeToLive_RoundTrips(JsonIgnoreCondition ignoreCondition, int? milliseconds)
    {
        JsonSerializerOptions options = new(McpTasksJsonContext.Default.Options) { DefaultIgnoreCondition = ignoreCondition };
        var original = new WorkingTaskNotificationParams
        {
            TaskId = "n1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            TimeToLive = milliseconds is null ? null : TimeSpan.FromMilliseconds(milliseconds.Value),
        };

        foreach (string json in new[] { JsonSerializer.Serialize<TaskStatusNotificationParams>(original, options), JsonSerializer.Serialize(original, options) })
        {
            AssertTimeToLive(json, milliseconds);
            var deserialized = Assert.IsType<WorkingTaskNotificationParams>(JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, options));
            Assert.Equal(original.TimeToLive, deserialized.TimeToLive);
            Assert.Equal(original.TimeToLive, JsonSerializer.Deserialize<WorkingTaskNotificationParams>(json, options)!.TimeToLive);
        }
    }

    [Theory]
    [MemberData(nameof(OutOfRangeOrFractionalTtls))]
    public static void TaskStatusNotificationParams_DeserializesOutOfRangeOrFractionalTtl_LikeTheTtlConverter(string ttlMs, TimeSpan expected)
    {
        string json = $$"""{"taskId":"t","status":"working","createdAt":"2025-01-01T00:00:00Z","lastUpdatedAt":"2025-01-01T00:00:00Z","ttlMs":{{ttlMs}}}""";

        var notification = JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, McpTasksJsonContext.Default.Options);

        Assert.Equal(expected, Assert.IsType<WorkingTaskNotificationParams>(notification).TimeToLive);
    }

    [Fact]
    public static void TaskStatusNotificationParams_Working_RoundTrip()
    {
        var original = new WorkingTaskNotificationParams
        {
            TaskId = "n1",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            StatusMessage = "Working on it",
        };

        string json = JsonSerializer.Serialize<TaskStatusNotificationParams>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, McpTasksJsonContext.Default.Options);

        var working = Assert.IsType<WorkingTaskNotificationParams>(deserialized);
        Assert.Equal("n1", working.TaskId);
        Assert.Equal("Working on it", working.StatusMessage);
    }

    [Fact]
    public static void TaskStatusNotificationParams_Completed_RoundTrip()
    {
        var resultPayload = JsonElement.Parse("""{"text":"done"}""");
        var original = new CompletedTaskNotificationParams
        {
            TaskId = "n2",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            Result = resultPayload,
        };

        string json = JsonSerializer.Serialize<TaskStatusNotificationParams>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, McpTasksJsonContext.Default.Options);

        var completed = Assert.IsType<CompletedTaskNotificationParams>(deserialized);
        Assert.Equal("n2", completed.TaskId);
        Assert.Equal("done", completed.Result.GetProperty("text").GetString());
    }

    [Fact]
    public static void TaskStatusNotificationParams_Failed_RoundTrip()
    {
        var errorPayload = JsonElement.Parse("""{"code":-1,"message":"boom"}""");
        var original = new FailedTaskNotificationParams
        {
            TaskId = "n3",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            Error = errorPayload,
        };

        string json = JsonSerializer.Serialize<TaskStatusNotificationParams>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, McpTasksJsonContext.Default.Options);

        var failed = Assert.IsType<FailedTaskNotificationParams>(deserialized);
        Assert.Equal("n3", failed.TaskId);
        Assert.Equal("boom", failed.Error.GetProperty("message").GetString());
    }

    [Fact]
    public static void TaskStatusNotificationParams_Cancelled_RoundTrip()
    {
        var original = new CancelledTaskNotificationParams
        {
            TaskId = "n4",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };

        string json = JsonSerializer.Serialize<TaskStatusNotificationParams>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, McpTasksJsonContext.Default.Options);

        Assert.IsType<CancelledTaskNotificationParams>(deserialized);
    }

    [Fact]
    public static void TaskStatusNotificationParams_InputRequired_RoundTrip()
    {
        var inputRequests = new Dictionary<string, InputRequest>
        {
            ["r1"] = new InputRequest { Method = "sampling/createMessage" }
        };
        var original = new InputRequiredTaskNotificationParams
        {
            TaskId = "n5",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            InputRequests = inputRequests,
        };

        string json = JsonSerializer.Serialize<TaskStatusNotificationParams>(original, McpTasksJsonContext.Default.Options);
        var deserialized = JsonSerializer.Deserialize<TaskStatusNotificationParams>(json, McpTasksJsonContext.Default.Options);

        var inputRequired = Assert.IsType<InputRequiredTaskNotificationParams>(deserialized);
        Assert.NotNull(inputRequired.InputRequests);
        Assert.Single(inputRequired.InputRequests);
    }

    #endregion

    #region ResultOrAlternate

    [Fact]
    public static void ResultOrAlternate_ImplicitConversion_FromResult()
    {
        CallToolResult callResult = new() { Content = [new TextContentBlock { Text = "hi" }] };

        ResultOrCreatedTask<CallToolResult> augmented = callResult;

        Assert.False(augmented.IsTask);
        Assert.Same(callResult, augmented.Result);
        Assert.Null(augmented.TaskCreated);
    }

    [Fact]
    public static void ResultOrAlternate_ImplicitConversion_FromCreateTaskResult()
    {
        CreateTaskResult taskCreated = new()
        {
            TaskId = "t1",
            Status = McpTaskStatus.Working,
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };

        ResultOrCreatedTask<CallToolResult> augmented = taskCreated;

        Assert.True(augmented.IsTask);
        Assert.Same(taskCreated, augmented.TaskCreated);
        Assert.Null(augmented.Result);
    }

    [Fact]
    public static void ResultOrAlternate_IsTask_FalseForResult_TrueForTask()
    {
        var result = new ResultOrCreatedTask<CallToolResult>(new CallToolResult());
        var task = new ResultOrCreatedTask<CallToolResult>(new CreateTaskResult
        {
            TaskId = "t",
            Status = McpTaskStatus.Working,
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        });

        Assert.False(result.IsTask);
        Assert.True(task.IsTask);
    }

    #endregion

    #region UpdateTaskResult / CancelTaskResult Wire Format

    [Fact]
    public static void UpdateTaskResult_WireResultType_IsComplete_WhenSet()
    {
        // SEP-2663: tasks/update responses use resultType="complete".
        var result = new UpdateTaskResult { ResultType = "complete" };
        string json = JsonSerializer.Serialize(result, McpTasksJsonContext.Default.Options);
        var node = JsonNode.Parse(json)!;

        Assert.Equal("complete", (string?)node["resultType"]);
    }

    [Fact]
    public static void CancelTaskResult_WireResultType_IsComplete_WhenSet()
    {
        // SEP-2663: tasks/cancel responses use resultType="complete".
        var result = new CancelTaskResult { ResultType = "complete" };
        string json = JsonSerializer.Serialize(result, McpTasksJsonContext.Default.Options);
        var node = JsonNode.Parse(json)!;

        Assert.Equal("complete", (string?)node["resultType"]);
    }

    #endregion

    private static void AssertTimeToLive(string json, int? milliseconds)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement ttl = document.RootElement.GetProperty("ttlMs");
        if (milliseconds is null)
        {
            Assert.Equal(JsonValueKind.Null, ttl.ValueKind);
        }
        else
        {
            Assert.Equal(milliseconds.Value, ttl.GetInt32());
        }
    }
}
