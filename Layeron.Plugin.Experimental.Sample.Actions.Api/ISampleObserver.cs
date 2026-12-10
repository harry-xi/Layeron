using Layeron.Plugin.Experimental;

namespace Layeron.Plugin.Experimental.Sample.Actions;

/// <summary>
/// Contract for a plugin that observes messages from the sample application plugin.
/// <para>
/// This is a real bidirectional seam: the app calls every observer, an observer may call back
/// through <c>reply</c>, and the app records the resulting state. The type lives in a
/// plugin-published contract assembly so the provider and every observer see the same
/// <see cref="ISampleObserver"/>.
/// </para>
/// <para>
/// The contract deliberately has no id member. The hub attributes a message to the plugin that
/// contributed the observer, which the registry records as
/// <see cref="ExtensionContribution{T}.OwnerPluginId"/>.
/// </para>
/// </summary>
[ExtensionPointId("experimental.sample.observers")]
public interface ISampleObserver
{
    /// <summary>
    /// Called for every message the application broadcasts.
    /// <paramref name="reply"/> sends a message back through the same hub.
    /// </summary>
    void OnMessage(SampleMessage message, Action<string> reply);
}

/// <summary>A message in the sample hub's transcript.</summary>
public sealed record SampleMessage(int Sequence, string From, string Text);

/// <summary>
/// Contract for a view a plugin brings to the host: the plugin creates its own window or control and
/// the host displays it.
/// <para>
/// The contract names no UI framework on purpose. A host whose UI stack is not decided yet only
/// needs the three rules that come from ownership, not from the widget library:
/// </para>
/// <list type="number">
/// <item><see cref="CreateView"/> runs in the plugin's load context, so the object it returns may be
/// a plugin type. It is what lets a plugin bring its own window without the host knowing it.</item>
/// <item>The returned object belongs to the host. The plugin must not cache it, and the host must
/// drop every reference to it when the contribution is removed.</item>
/// <item>Registration only guarantees that the object is provided. Creating, showing, closing and
/// disposing it is the host's responsibility; a failure there is the caller's, not the registry's.</item>
/// </list>
/// <para>
/// The UI framework assembly itself must be host-carried: if a plugin loads a private copy, the type
/// the host sees is a different identity and the view cannot be displayed.
/// </para>
/// </summary>
[ExtensionPointId("experimental.sample.views")]
public interface IPluginView
{
    /// <summary>Title the host may show for this view.</summary>
    string Title { get; }

    /// <summary>
    /// Creates the plugin's own window or control. Called by the host, normally on its UI thread.
    /// </summary>
    object CreateView();
}
