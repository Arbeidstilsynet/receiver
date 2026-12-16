using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Arbeidstilsynet.Receiver.Model.Request;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;

namespace Arbeidstilsynet.MeldingerReceiver.App.WebApi.Controllers;

[ApiController]
[Route("[controller]")]
public class SubscriptionsController(
    ISubscriptionService subscriptionService,
    IValidator<RenameConsumerBody> renameConsumerBodyValidator
) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<ConsumerManifest>> PostSubscription(
        [FromBody] ConsumerManifest consumerManifest
    )
    {
        return await subscriptionService.CreateSubscription(consumerManifest);
    }

    [HttpGet]
    public async Task<ActionResult<List<ConsumerManifest>>> GetSubscriptions()
    {
        return (await subscriptionService.GetAllSubscriptions()).ToList();
    }

    /// <summary>
    /// Deletes a consumer registration, its read state (consumer group) on the notification stream and its dead-letter queue.
    /// Altinn subscriptions are only removed for apps no other consumer is registered for.
    /// </summary>
    /// <param name="consumerName">The consumer to delete.</param>
    /// <param name="force">Delete even if the consumer has unacknowledged or dead-lettered messages.</param>
    /// <param name="cancellationToken"></param>
    /// <response code="204">The consumer was deleted.</response>
    /// <response code="404">No consumer with the given name exists.</response>
    /// <response code="409">The consumer has unacknowledged or dead-lettered messages.</response>
    [HttpDelete("{consumerName}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteSubscription(
        [FromRoute] string consumerName,
        [FromQuery] bool force = false,
        CancellationToken cancellationToken = default
    )
    {
        await subscriptionService.DeleteSubscription(consumerName, force, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Renames a consumer. Its read position, unacknowledged messages and dead-letter queue are moved to the new name,
    /// and the old registration and consumer group are removed. Stop the consumer application before
    /// renaming, and start it with the new name afterwards.
    /// </summary>
    /// <param name="consumerName">The current consumer name.</param>
    /// <param name="body">The new consumer name.</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The consumer was renamed.</response>
    /// <response code="400">The new name is invalid.</response>
    /// <response code="404">No consumer with the given name exists.</response>
    /// <response code="409">The new name is already taken.</response>
    [HttpPost("{consumerName}/rename")]
    [ProducesResponseType<ConsumerManifest>(StatusCodes.Status200OK)]
    [ProducesResponseType<string>(StatusCodes.Status400BadRequest, "text/plain")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ConsumerManifest>> RenameSubscription(
        [FromRoute] string consumerName,
        [FromBody] RenameConsumerBody body,
        CancellationToken cancellationToken
    )
    {
        var validationResult = await renameConsumerBodyValidator.ValidateAsync(
            body,
            cancellationToken
        );
        if (!validationResult.IsValid)
        {
            return BadRequest(validationResult.ToString());
        }
        if (body.NewConsumerName == consumerName)
        {
            return BadRequest("The new consumer name must differ from the current one.");
        }

        return await subscriptionService.RenameSubscription(
            consumerName,
            body.NewConsumerName,
            cancellationToken
        );
    }
}
