using Arbeidstilsynet.Receiver.Model.Request;
using FluentValidation;

namespace Arbeidstilsynet.MeldingerReceiver.App.WebApi.Validation;

internal class RenameConsumerBodyValidator : AbstractValidator<RenameConsumerBody>
{
    public RenameConsumerBodyValidator()
    {
        RuleFor(x => x.NewConsumerName)
            .NotEmpty()
            .Must(x => x == null || x.Trim() == x)
            .WithMessage(
                $"{nameof(RenameConsumerBody.NewConsumerName)} must not have leading or trailing whitespace"
            );
    }
}
