using System;

namespace FeatureHubSDK
{
  public class ExceptionEvent
  {
    public readonly String Message;
    public readonly Exception Exception;

    public ExceptionEvent(string message, Exception exception)
    {
      this.Message = message;
      this.Exception = exception;
    }
  }

  public static class FeatureLogging
  {
    // Attach event handler to receive Trace level logs
    public static EventHandler<string> TraceLogger = (sender, args) => { };
    // Attach event handler to receive Debug level logs
    public static EventHandler<string> DebugLogger = (sender, args) => { };
    // Attach event handler to receive Info level logs
    public static EventHandler<string> InfoLogger = (sender, args) => { };
    // Attach event handler to receive Warn level logs
    public static EventHandler<string> WarnLogger = (sender, args) => { };
    // Attach event handler to receive Error level logs
    public static EventHandler<string> ErrorLogger = (sender, args) => { };
    public static EventHandler<ExceptionEvent> ExceptionLogger = (sender, args) => { };
  }

  /// <summary>
  /// Writes to FeatureLogging. An application's logger that throws never affects the SDK.
  /// </summary>
  internal static class Log
  {
    public static void Trace(object sender, string message) => Write(FeatureLogging.TraceLogger, sender, message);
    public static void Info(object sender, string message) => Write(FeatureLogging.InfoLogger, sender, message);
    public static void Warn(object sender, string message) => Write(FeatureLogging.WarnLogger, sender, message);
    public static void Error(object sender, string message) => Write(FeatureLogging.ErrorLogger, sender, message);

    public static void Exception(object sender, string message, Exception exception) =>
      Write(FeatureLogging.ExceptionLogger, sender, new ExceptionEvent(message, exception));

    private static void Write<T>(EventHandler<T> logger, object sender, T message)
    {
      try
      {
        logger?.Invoke(sender, message);
      }
      catch (Exception)
      {
        // there is nowhere left to say so
      }
    }
  }
}
