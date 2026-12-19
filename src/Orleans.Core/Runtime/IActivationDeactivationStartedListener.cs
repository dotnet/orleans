namespace Orleans.Runtime;

/// <summary>
/// A grain-scoped component that is notified when its activation starts deactivating, before in-flight requests have completed.
/// </summary>
internal interface IActivationDeactivationStartedListener
{
    /// <summary>
    /// Called once when the activation starts deactivating.
    /// </summary>
    void OnDeactivationStarted();
}
