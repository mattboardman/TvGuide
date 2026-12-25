using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

[ApiController]
[Route("api/tvguide")]
[Authorize(Policy = "RequiresElevation")]
public class SuggestionController : ControllerBase
{
    private readonly SuggestionService _suggestionService;
    private readonly ScheduleGenerator _scheduleGenerator;
    private readonly HlsManager _hlsManager;
    private readonly ILogger<SuggestionController> _logger;

    public SuggestionController(
        SuggestionService suggestionService,
        ScheduleGenerator scheduleGenerator,
        HlsManager hlsManager,
        ILogger<SuggestionController> logger)
    {
        _suggestionService = suggestionService;
        _scheduleGenerator = scheduleGenerator;
        _hlsManager = hlsManager;
        _logger = logger;
    }

    /// <summary>
    /// Starts the single bounded suggestion job. If a job is already running, its
    /// job ID is returned instead of starting another billable request.
    /// </summary>
    [HttpPost("suggestions")]
    public IActionResult StartSuggestions()
    {
        var config = Plugin.GetCurrentConfiguration();
        if (string.IsNullOrWhiteSpace(config.OpenAiApiKey))
        {
            return BadRequest(new { error = "OpenAI API key is not configured." });
        }

        var start = _suggestionService.Start();
        return Accepted(new
        {
            started = start.Started,
            status = start.Job.Status,
            jobId = start.Job.JobId,
        });
    }

    /// <summary>
    /// Polls for suggestion results. Returns status + results when done.
    /// </summary>
    [HttpGet("suggestions")]
    public IActionResult GetSuggestions([FromQuery] Guid? jobId = null)
    {
        var result = _suggestionService.GetResult(jobId);

        if (result is null)
        {
            return jobId.HasValue
                ? NotFound(new { error = "Suggestion job was not found." })
                : Ok(new { status = SuggestionJobStatus.Idle, suggestions = Array.Empty<ChannelSuggestion>() });
        }

        return Ok(result);
    }

    /// <summary>
    /// Cancels the active suggestion job.
    /// </summary>
    [HttpDelete("suggestions")]
    public IActionResult CancelSuggestions([FromQuery] Guid? jobId = null)
    {
        return _suggestionService.Cancel(jobId)
            ? Accepted(new { status = "cancelling" })
            : NotFound(new { error = "A matching running suggestion job was not found." });
    }

    /// <summary>
    /// Reports whether a key is stored without returning the key itself.
    /// </summary>
    [HttpGet("suggestions/settings")]
    public IActionResult GetSuggestionSettings()
    {
        var config = Plugin.GetCurrentConfiguration();
        return Ok(new
        {
            apiKeyConfigured = !string.IsNullOrWhiteSpace(config.OpenAiApiKey),
            maxItemsPerJob = SuggestionService.MaxItemsPerJob,
            itemsPerBatch = SuggestionService.ItemsPerBatch,
        });
    }

    /// <summary>
    /// Replaces the stored OpenAI API key. Blank keys are deliberately rejected so
    /// that leaving the masked field blank preserves the existing value.
    /// </summary>
    [HttpPut("suggestions/api-key")]
    public IActionResult UpdateSuggestionApiKey([FromBody] SuggestionApiKeyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ApiKey))
        {
            return BadRequest(new { error = "A non-blank OpenAI API key is required." });
        }

        if (request.ApiKey.Trim().Length > 512)
        {
            return BadRequest(new { error = "The OpenAI API key is too long." });
        }

        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(500, new { error = "Plugin not initialized." });
        }

        plugin.SetOpenAiApiKey(request.ApiKey);
        return NoContent();
    }

    /// <summary>
    /// Explicitly removes the stored OpenAI API key.
    /// </summary>
    [HttpDelete("suggestions/api-key")]
    public IActionResult ClearSuggestionApiKey()
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(500, new { error = "Plugin not initialized." });
        }

        plugin.SetOpenAiApiKey(string.Empty);
        return NoContent();
    }

    [HttpPost("reshuffle")]
    public IActionResult Reshuffle()
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(500, new { error = "Plugin not initialized." });
        }

        plugin.Configuration.ScheduleEpoch++;
        plugin.SaveConfiguration();

        _scheduleGenerator.ClearCache();
        _hlsManager.StopAllSessions();

        _logger.LogInformation("Schedule reshuffled, epoch is now {Epoch}", plugin.Configuration.ScheduleEpoch);

        return Ok(new { epoch = plugin.Configuration.ScheduleEpoch });
    }
}

public sealed class SuggestionApiKeyRequest
{
    public string ApiKey { get; set; } = string.Empty;
}

[ApiController]
[Route("api/tvguide/channel-numbering")]
[Authorize(Policy = "RequiresElevation")]
public sealed class ChannelNumberingController : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        var settings = Plugin.Instance!.Numbering.Read();
        return Content(JsonFormatter.Default.Format(settings), "application/json");
    }

    [HttpPut]
    [Consumes("application/json")]
    [RequestSizeLimit(1048576)]
    public async Task<IActionResult> Update(CancellationToken token)
    {
        using var reader = new StreamReader(Request.Body);
        var json = await reader.ReadToEndAsync(token).ConfigureAwait(false);
        try
        {
            var settings = ChannelNumbering.Parser.ParseJson(json);
            Plugin.Instance!.Numbering.Save(settings);
            return NoContent();
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException)
        {
            return BadRequest("Invalid channel numbering settings.");
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}

[ApiController]
[Route("api/tvguide/channels/{id:guid}/icon")]
[Authorize(Policy = "RequiresElevation")]
public sealed class ChannelIconController : ControllerBase
{
    private readonly ChannelManager _channels;
    private readonly MediaBrowser.Controller.Drawing.IImageEncoder _encoder;

    public ChannelIconController(ChannelManager channels, MediaBrowser.Controller.Drawing.IImageEncoder encoder)
    {
        _channels = channels;
        _encoder = encoder;
    }

    [HttpGet]
    public IActionResult Get(Guid id)
    {
        if (FindChannel(id) is null) return NotFound();
        var path = ChannelManager.CustomIconPath(id);
        return PhysicalFile(System.IO.File.Exists(path) ? path : ChannelManager.DefaultIcon(), "image/png");
    }

    [HttpPost]
    [Consumes("image/png")]
    [RequestSizeLimit(1048576)]
    public async System.Threading.Tasks.Task<IActionResult> Upload(Guid id, System.Threading.CancellationToken token)
    {
        var channel = FindChannel(id);
        if (channel is null) return NotFound();
        var path = ChannelManager.CustomIconPath(id);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".png";
        try
        {
            await using (var output = System.IO.File.Create(temporary))
            {
                await Request.Body.CopyToAsync(output, token).ConfigureAwait(false);
            }

            using (var input = System.IO.File.OpenRead(temporary))
            {
                var header = new byte[24];
                if (input.Read(header) != header.Length
                    || !header.AsSpan(0, 8).SequenceEqual(new byte[] {137, 80, 78, 71, 13, 10, 26, 10})
                    || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)) != 640
                    || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)) != 360)
                    return BadRequest("Expected a 640 × 360 PNG.");
            }

            try
            {
                var size = _encoder.GetImageSize(temporary);
                if (size.Width != 640 || size.Height != 360) return BadRequest("Invalid thumbnail.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return BadRequest("Unreadable thumbnail.");
            }

            System.IO.File.Move(temporary, path, true);
            await _channels.ApplyCustomIconAsync(channel, path, token).ConfigureAwait(false);
            return NoContent();
        }
        finally
        {
            System.IO.File.Delete(temporary);
        }
    }

    private static CustomChannelDefinition? FindChannel(Guid id)
        => Plugin.GetCurrentConfiguration().CustomChannels.Find(channel =>
            Guid.TryParse(channel.Id, out var candidate) && candidate == id);
}
