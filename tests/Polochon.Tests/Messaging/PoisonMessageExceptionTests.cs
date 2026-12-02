using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Results;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for <see cref="PoisonMessageException.IsPoison"/>: which exceptions mean the message
    /// itself is invalid (dead-lettered) rather than that handling it failed this time (retried).
    /// </summary>
    public sealed class PoisonMessageExceptionTests
    {
        /// <summary>Explicit poison and validation failures are poison.</summary>
        [Fact(DisplayName = "PoisonMessageException and MessageValidationException are poison")]
        public void PoisonAndValidationExceptionsArePoison()
        {
            Assert.True(PoisonMessageException.IsPoison(new PoisonMessageException("bad")));
            Assert.True(PoisonMessageException.IsPoison(new MessageValidationException("bad")));
        }

        /// <summary>Anything else is a failure of the process, retried.</summary>
        [Fact(DisplayName = "Other exceptions are not poison")]
        public void OtherExceptionsAreNotPoison()
        {
            Assert.False(PoisonMessageException.IsPoison(new InvalidOperationException()));
            Assert.False(PoisonMessageException.IsPoison(new TimeoutException()));
            Assert.False(PoisonMessageException.IsPoison(new AggregateException()));
        }

        /// <summary>By default, a converter's failure is poison only when its command failed validation; the converter can say otherwise.</summary>
        [Fact(DisplayName = "IntegrationEventHandlingException is poison for a validation failure, or when flagged")]
        public void HandlingExceptionIsPoisonOnlyForValidationFailure()
        {
            var integrationEvent = new TestIntegrationEvent("x");

            var validation = new IntegrationEventHandlingException(integrationEvent, CommandResult.Failure(ResultCode.ValidationFailed));
            var withErrors = new IntegrationEventHandlingException(
                integrationEvent,
                CommandResult.Failure(new ResultCode { Code = -42, Status = "QUANTITY_INVALID" }, [new ValidationError { Code = new ResultCode { Code = -42, Status = "QUANTITY_INVALID" }, Message = "Must be positive.", MemberName = "Quantity" }]));
            var unexpected = new IntegrationEventHandlingException(integrationEvent, CommandResult.Failure(ResultCode.UnexpectedError));
            var business = new IntegrationEventHandlingException(integrationEvent, CommandResult.Failure(new ResultCode { Code = -10, Status = "OUT_OF_STOCK" }));

            Assert.True(validation.IsPoison);
            Assert.True(new IntegrationEventHandlingException(integrationEvent, CommandResult.Failure(ResultCode.UnexpectedError), isPoison: true).IsPoison);
            Assert.True(PoisonMessageException.IsPoison(validation));
            Assert.True(PoisonMessageException.IsPoison(withErrors));
            Assert.False(PoisonMessageException.IsPoison(unexpected));
            Assert.False(PoisonMessageException.IsPoison(business));
        }

        /// <summary>An aggregate is poison only when every inner exception is.</summary>
        [Fact(DisplayName = "An AggregateException is poison only when all its inner exceptions are")]
        public void AggregateIsPoisonOnlyWhenAllInnerAre()
        {
            Assert.True(PoisonMessageException.IsPoison(new AggregateException(new PoisonMessageException(), new MessageValidationException())));
            Assert.False(PoisonMessageException.IsPoison(new AggregateException(new PoisonMessageException(), new TimeoutException())));
        }

        /// <summary>Guards against a missing exception.</summary>
        [Fact(DisplayName = "IsPoison without an exception throws")]
        public void IsPoisonWithoutExceptionThrows()
            => Assert.Throws<ArgumentNullException>(() => PoisonMessageException.IsPoison(null!));
    }
}
