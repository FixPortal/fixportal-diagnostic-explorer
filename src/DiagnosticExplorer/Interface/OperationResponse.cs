namespace DiagnosticExplorer;

public class OperationResponse
{
    public bool IsSuccess { get; set; }
    public string Result { get; set; }
    public string ErrorMessage { get; set; }
    public string ErrorDetail { get; set; }

    /// <summary>
    ///     The caller does not know whether the action ran: the service stopped waiting (timeout) or lost
    ///     the agent after sending it. A retry of the same operator action must reuse its request id so
    ///     the agent joins the first run. False for every answer that came from the agent or from a
    ///     refusal before anything was sent.
    /// </summary>
    public bool OutcomeUnknown { get; set; }

    /// <summary>
    ///     Nothing reached the agent (unknown process, not connected), so the request id of an earlier
    ///     attempt at the same action is unaffected by this answer.
    /// </summary>
    public bool NotSent { get; set; }

    public static OperationResponse Success()
    {
        return new OperationResponse { IsSuccess = true };
    }

    public static OperationResponse Success(string result)
    {
        return new OperationResponse { IsSuccess = true, Result = result };
    }

    public static OperationResponse Error(string message)
    {
        return new OperationResponse { IsSuccess = false, ErrorMessage = message };
    }

    public static OperationResponse Error(string message, string detail)
    {
        return new OperationResponse
        {
            IsSuccess = false,
            ErrorMessage = message,
            ErrorDetail = detail,
        };
    }
}
