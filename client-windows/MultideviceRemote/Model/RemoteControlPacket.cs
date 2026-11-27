using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultideviceRemote.Model;

public enum RemoteSystemAction
{
    BACK,
    HOME,
    RECENTS,
    NOTIFICATIONS,
    LOCK_SCREEN
}

/// <summary>
/// Paket kontrol input P2P — 100% kompatibel dengan Kotlinx Serialization Android (ControlPacketCodec).
/// Polimorfik dengan discriminator "kind".
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(TouchTapPacket), typeDiscriminator: "tap")]
[JsonDerivedType(typeof(TouchSwipePacket), typeDiscriminator: "swipe")]
[JsonDerivedType(typeof(MouseMovePacket), typeDiscriminator: "mouse_move")]
[JsonDerivedType(typeof(MouseButtonPacket), typeDiscriminator: "mouse_btn")]
[JsonDerivedType(typeof(MouseScrollPacket), typeDiscriminator: "scroll")]
[JsonDerivedType(typeof(KeyEventPacket), typeDiscriminator: "key")]
[JsonDerivedType(typeof(SystemKeyPacket), typeDiscriminator: "sys")]
[JsonDerivedType(typeof(TextInputPacket), typeDiscriminator: "text")]
[JsonDerivedType(typeof(QualityChangePacket), typeDiscriminator: "quality")]
[JsonDerivedType(typeof(HeartbeatPingPacket), typeDiscriminator: "ping")]
[JsonDerivedType(typeof(HeartbeatPongPacket), typeDiscriminator: "pong")]
[JsonDerivedType(typeof(CursorModePacket), typeDiscriminator: "cursor_mode")]
[JsonDerivedType(typeof(CursorShapePacket), typeDiscriminator: "cursor_shape")]
public abstract record RemoteControlPacket
{
    public static RemoteControlPacket Tap(float xNorm, float yNorm, bool isLongPress = false) =>
        new TouchTapPacket(xNorm, yNorm, isLongPress);

    public static RemoteControlPacket Swipe(float startX, float startY, float endX, float endY, long durationMs = 220L) =>
        new TouchSwipePacket(startX, startY, endX, endY, durationMs);

    public static RemoteControlPacket MouseMove(float xNorm, float yNorm) =>
        new MouseMovePacket(xNorm, yNorm);

    public static RemoteControlPacket MouseButton(float xNorm, float yNorm, string button, string action) =>
        new MouseButtonPacket(xNorm, yNorm, button, action);

    public static RemoteControlPacket MouseScroll(float xNorm, float yNorm, float deltaX, float deltaY) =>
        new MouseScrollPacket(xNorm, yNorm, deltaX, deltaY);

    public static RemoteControlPacket KeyEvent(string key, bool ctrl = false, bool alt = false, bool shift = false, bool meta = false) =>
        new KeyEventPacket(key, ctrl, alt, shift, meta);

    public static RemoteControlPacket SystemKey(RemoteSystemAction action) =>
        new SystemKeyPacket(action.ToString());

    public static RemoteControlPacket TextInput(string text) =>
        new TextInputPacket(text);

    public static RemoteControlPacket QualityChange(string preset) =>
        new QualityChangePacket(preset);

    public static RemoteControlPacket Ping() =>
        new HeartbeatPingPacket(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public static RemoteControlPacket Pong(long sentEpochMs) =>
        new HeartbeatPongPacket(sentEpochMs);

    public static RemoteControlPacket CursorMode(bool hideInVideo) =>
        new CursorModePacket(hideInVideo);

    public static RemoteControlPacket CursorShape(bool visible, int width, int height, int hotX, int hotY, string rgbaB64) =>
        new CursorShapePacket(visible, width, height, hotX, hotY, rgbaB64);
}

public sealed record TouchTapPacket(
    [property: JsonPropertyName("xNorm")] float XNorm,
    [property: JsonPropertyName("yNorm")] float YNorm,
    [property: JsonPropertyName("isLongPress")] bool IsLongPress = false
) : RemoteControlPacket;

public sealed record TouchSwipePacket(
    [property: JsonPropertyName("startX")] float StartX,
    [property: JsonPropertyName("startY")] float StartY,
    [property: JsonPropertyName("endX")] float EndX,
    [property: JsonPropertyName("endY")] float EndY,
    [property: JsonPropertyName("durationMs")] long DurationMs = 220L
) : RemoteControlPacket;

public sealed record MouseMovePacket(
    [property: JsonPropertyName("xNorm")] float XNorm,
    [property: JsonPropertyName("yNorm")] float YNorm
) : RemoteControlPacket;

public sealed record MouseButtonPacket(
    [property: JsonPropertyName("xNorm")] float XNorm,
    [property: JsonPropertyName("yNorm")] float YNorm,
    [property: JsonPropertyName("button")] string Button,
    [property: JsonPropertyName("action")] string Action
) : RemoteControlPacket;

public sealed record MouseScrollPacket(
    [property: JsonPropertyName("xNorm")] float XNorm,
    [property: JsonPropertyName("yNorm")] float YNorm,
    [property: JsonPropertyName("deltaX")] float DeltaX,
    [property: JsonPropertyName("deltaY")] float DeltaY
) : RemoteControlPacket;

public sealed record KeyEventPacket(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("ctrl")] bool Ctrl = false,
    [property: JsonPropertyName("alt")] bool Alt = false,
    [property: JsonPropertyName("shift")] bool Shift = false,
    [property: JsonPropertyName("meta")] bool Meta = false
) : RemoteControlPacket;

public sealed record SystemKeyPacket(
    [property: JsonPropertyName("action")] string Action
) : RemoteControlPacket;

public sealed record TextInputPacket(
    [property: JsonPropertyName("text")] string Text
) : RemoteControlPacket;

public sealed record QualityChangePacket(
    [property: JsonPropertyName("preset")] string Preset
) : RemoteControlPacket;

public sealed record HeartbeatPingPacket(
    [property: JsonPropertyName("sentEpochMs")] long SentEpochMs
) : RemoteControlPacket;

public sealed record HeartbeatPongPacket(
    [property: JsonPropertyName("echoedEpochMs")] long EchoedEpochMs
) : RemoteControlPacket;

public sealed record CursorModePacket(
    [property: JsonPropertyName("hideInVideo")] bool HideInVideo
) : RemoteControlPacket;

public sealed record CursorShapePacket(
    [property: JsonPropertyName("visible")] bool Visible,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("hotX")] int HotX,
    [property: JsonPropertyName("hotY")] int HotY,
    [property: JsonPropertyName("rgbaB64")] string RgbaB64
) : RemoteControlPacket;

/// <summary>Codec helper untuk serialisasi / deserialisasi paket kontrol.</summary>
public static class ControlPacketCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static byte[] Encode(RemoteControlPacket packet) =>
        JsonSerializer.SerializeToUtf8Bytes(packet, Options);

    public static RemoteControlPacket? Decode(byte[] bytes) =>
        JsonSerializer.Deserialize<RemoteControlPacket>(bytes, Options);
}
