namespace GearQueue.Options.Validation;

public class BatchOptionsValidator : IValidator<BatchOptions>
{
    // CancellationTokenSource / Task.Delay accept at most int.MaxValue milliseconds
    private static readonly TimeSpan MaxTimeLimit = TimeSpan.FromMilliseconds(int.MaxValue);

    public ValidationResult Validate(BatchOptions options)
    {
        var errors = new List<string>();

        if (options.Size < 1)
        {
            errors.Add("Batch size must be at least 1");
        }

        if (options.TimeLimit <= TimeSpan.Zero)
        {
            errors.Add("Batch time limit must be greater than zero");
        }
        else if (options.TimeLimit > MaxTimeLimit)
        {
            errors.Add($"Batch time limit must not exceed {MaxTimeLimit}");
        }

        return new ValidationResult(errors);
    }
}
