# Polochon.Validation.FluentValidation

Runs a Polochon module's [FluentValidation](https://docs.fluentvalidation.net/) validators before its command and query handlers. A command that fails validation returns a failed `CommandResult` carrying every validation error, reported with the first failure's `ResultCode`, and its handler never runs.

## Install

```sh
dotnet add package Polochon.Validation.FluentValidation
```

## Quick start

Write a validator for the message, as usual with FluentValidation:

```csharp
public sealed class CreateItemCommandValidator : AbstractValidator<CreateItemCommand>
{
    public CreateItemCommandValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty()
            .MaximumLength(100).WithResultCode(InventoryErrors.ItemNameLength);
    }
}
```

Then register the module's validators in its own services:

```csharp
protected override void ConfigureAdditionalServices(IServiceCollection services)
{
    services.AddPolochonFluentValidation(typeof(CreateItemCommandValidator).Assembly);
}
```

Without this call, the module's validators are never run, and nothing fails to tell you.

## Result codes

`WithResultCode(code)` attaches a `ResultCode` from the module's catalog to a rule. When that rule is the first to fail, the command's result reports it; a failing rule without one is reported as `ResultCode.ValidationFailed`. Every failure is kept in `CommandResult.Errors`, with its code, message and member name.

```csharp
var result = await dispatcher.SendCommandAsync(new CreateItemCommand(""));
// result.Result == ResultCode.ValidationFailed, result.Errors lists each failure
```

A query that fails validation throws `MessageValidationException`, which carries the same errors.

## How it works

`AddPolochonFluentValidation` registers every concrete `IValidator<T>` of the assembly in the module's container, and an adapter that runs all the validators of a message, in registration order, as a Polochon message validator. Validators are resolved in the message's DI scope, so they can depend on the module's scoped services.

See the [repository's README](https://github.com/Shinboku-io/polochon#readme) for the rest of the message pipeline.
