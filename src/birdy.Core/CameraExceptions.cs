namespace birdy.Core;

public abstract class CameraException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The camera sleeps, dropped the connection or stopped answering. Trying again later can help.</summary>
public sealed class CameraUnreachableException(string message, Exception? inner = null) : CameraException(message, inner);

/// <summary>The camera answered a request with a code other than 100.</summary>
public class CameraRefusedException(string request, int code)
    : CameraException($"The camera refused {request} (code {code}).")
{
    public int Code { get; } = code;
}

/// <summary>The camera did not accept the user name and password.</summary>
public sealed class CameraLoginException(int code) : CameraRefusedException("the login", code);

/// <summary>The camera sent something that does not fit the protocol, or an incomplete file.</summary>
public sealed class CameraProtocolException(string message, Exception? inner = null) : CameraException(message, inner);
