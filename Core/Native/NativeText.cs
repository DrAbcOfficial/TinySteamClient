using System.Runtime.InteropServices;
using System.Text;

namespace TinySteamClient.Native;

/// <summary>Helpers for the UTF-8 strings that cross the C ABI.</summary>
internal static unsafe class NativeText
{
    /// <summary>Guards <see cref="s_interned"/> and the memory it hands out. Taken on the first
    /// sight of a string only: every caller asks for a text that was interned long ago.</summary>
    private static readonly Lock s_gate = new();

    private static readonly Dictionary<string, nint> s_interned = new(StringComparer.Ordinal);

    /// <summary>The NUL-terminated UTF-8 string at <paramref name="pointer"/>, or null.</summary>
    public static string? Read(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringUTF8(pointer);

    /// <summary>Returns a NUL-terminated UTF-8 copy that stays valid for the life of the core.</summary>
    public static nint Intern(string value)
    {
        lock (s_gate)
        {
            if (!s_interned.TryGetValue(value, out nint memory))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
                memory = (nint)NativeMemory.Alloc((nuint)bytes.Length);
                fixed (byte* source = bytes)
                {
                    Buffer.MemoryCopy(source, (void*)memory, bytes.Length, bytes.Length);
                }

                s_interned.Add(value, memory);
            }

            return memory;
        }
    }
}
