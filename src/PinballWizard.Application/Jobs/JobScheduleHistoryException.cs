namespace PinballWizard.Application.Jobs;

public sealed class JobScheduleHistoryException : Exception
{
    public JobScheduleHistoryException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
