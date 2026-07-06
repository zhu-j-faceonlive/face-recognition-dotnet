using System.Runtime.InteropServices;

namespace FaceRecognition.Api;

/// <summary>
/// SDK status codes returned by the FaceOnLive native engine.
/// Mirrors the values used by the official FaceOnLive .NET / Windows Face SDK.
/// </summary>
public enum SdkStatus
{
    SdkSuccess = 0,
    SdkLicenseKeyError = -1,
    SdkLicenseAppIdError = -2,
    SdkLicenseExpired = -3,
    SdkNoActivated = -4,
    SdkInitError = -5,
}

/// <summary>
/// Machine binding type passed to <see cref="FaceSdk.Activate"/>.
/// </summary>
public enum MachineType
{
    /// <summary>Bind the license to this physical machine (default).</summary>
    Machine = 0,
    /// <summary>Bind for cloud/VM style deployments.</summary>
    Cloud = 1,
}

/// <summary>
/// Raised whenever the native engine or its license is unavailable / rejected.
/// We deliberately throw instead of fabricating a result — a biometric API must
/// never return made-up matches or liveness scores.
/// </summary>
public sealed class FaceSdkException : Exception
{
    public SdkStatus? Status { get; }

    public FaceSdkException(string message, SdkStatus? status = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>
/// Managed wrapper over the FaceOnLive native face engine.
///
/// ─────────────────────────── BINDING SEAM ───────────────────────────
/// The methods in the nested <see cref="Native"/> class are P/Invoke
/// [DllImport] declarations. They are resolved at RUNTIME against the
/// licensed native shared library (libfaceonlive.dll / .so / .dylib).
///
/// Because DllImport binds lazily at runtime, `dotnet build` succeeds even
/// when the proprietary library is NOT present on the build machine — the
/// library only has to exist when you actually call these endpoints.
///
/// The entrypoint names/signatures below are REPRESENTATIVE. Map them to the
/// exact exported symbols of your licensed SDK build (or use the managed
/// `FaceSDK` class that the official SDK also ships — its high-level API is
/// Activate/Init/DetectFaces/ExtractTemplate/Compare, matching this wrapper).
/// See https://faceonlive.com/docs/ and the FaceOnLive GitHub org.
/// ─────────────────────────────────────────────────────────────────────
/// </summary>
public sealed class FaceSdk : IDisposable
{
    private readonly string _libraryName;
    private bool _activated;
    private bool _initialized;

    /// <summary>Template size (bytes) returned by the native extractor.</summary>
    public const int TemplateSize = 2048;

    public bool IsActivated => _activated;
    public bool IsInitialized => _initialized;

    /// <param name="libraryName">
    /// Base name (or full path) of the native library, e.g. "libfaceonlive".
    /// The OS resolves the platform-specific extension at runtime.
    /// </param>
    public FaceSdk(string libraryName)
    {
        if (string.IsNullOrWhiteSpace(libraryName))
            throw new ArgumentException("Native library name must be provided.", nameof(libraryName));

        _libraryName = libraryName;

        // Redirect the "libfaceonlive" import name (see Native.Lib) to the
        // configured library so the same build works with any path/name.
        NativeLibrary.SetDllImportResolver(typeof(FaceSdk).Assembly, ResolveNative);
    }

    private IntPtr ResolveNative(string name, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Native.Lib)
            return IntPtr.Zero; // fall back to default resolution

        // Try the configured name/path first, then a couple of common variants.
        foreach (var candidate in EnumerateCandidates(_libraryName))
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle))
                return handle;
        }
        return IntPtr.Zero; // let the default resolver raise DllNotFoundException
    }

    private static IEnumerable<string> EnumerateCandidates(string configured)
    {
        yield return configured;

        // If a bare name was given, also try platform-decorated variants.
        if (!configured.Contains(Path.DirectorySeparatorChar) && !Path.HasExtension(configured))
        {
            if (OperatingSystem.IsWindows())
            {
                yield return configured + ".dll";
                yield return configured.StartsWith("lib") ? configured[3..] : "lib" + configured;
            }
            else if (OperatingSystem.IsMacOS())
            {
                yield return configured + ".dylib";
            }
            else
            {
                yield return configured + ".so";
            }
        }
    }

    /// <summary>
    /// Activate the SDK with your license key. Returns 0 (SdkSuccess) on success.
    /// </summary>
    public int Activate(string license, int machineType)
    {
        if (string.IsNullOrWhiteSpace(license))
            throw new FaceSdkException("License key is empty. Set FACEONLIVE_LICENSE_KEY.", SdkStatus.SdkLicenseKeyError);

        int rc;
        try
        {
            rc = Native.Activate(license, machineType);
        }
        catch (DllNotFoundException ex)
        {
            throw NativeMissing(ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw EntryMissing(ex);
        }

        _activated = rc == (int)SdkStatus.SdkSuccess;
        return rc;
    }

    /// <summary>
    /// Initialize the engine (loads models). Must be called after a successful
    /// <see cref="Activate"/>. Returns 0 (SdkSuccess) on success.
    /// </summary>
    public int Init()
    {
        if (!_activated)
            throw new FaceSdkException("SDK not activated. Call Activate() first.", SdkStatus.SdkNoActivated);

        int rc;
        try
        {
            rc = Native.Init();
        }
        catch (DllNotFoundException ex)
        {
            throw NativeMissing(ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw EntryMissing(ex);
        }

        _initialized = rc == (int)SdkStatus.SdkSuccess;
        return rc;
    }

    /// <summary>
    /// Detect faces in an encoded image (JPEG/PNG bytes). Each returned
    /// <see cref="Face"/> carries a passive-liveness score and landmarks.
    /// </summary>
    public Face[] DetectFaces(byte[] image)
    {
        EnsureReady();
        if (image is null || image.Length == 0)
            throw new ArgumentException("Image bytes are empty.", nameof(image));

        int count;
        IntPtr facesPtr;
        int rc;
        try
        {
            rc = Native.DetectFaces(image, image.Length, out facesPtr, out count);
        }
        catch (DllNotFoundException ex) { throw NativeMissing(ex); }
        catch (EntryPointNotFoundException ex) { throw EntryMissing(ex); }

        if (rc != (int)SdkStatus.SdkSuccess)
            throw new FaceSdkException($"DetectFaces failed with status {rc}.", ToStatus(rc));

        try
        {
            if (count <= 0 || facesPtr == IntPtr.Zero)
                return Array.Empty<Face>();

            var faces = new Face[count];
            int stride = Marshal.SizeOf<NativeFace>();
            for (int i = 0; i < count; i++)
            {
                var nf = Marshal.PtrToStructure<NativeFace>(facesPtr + i * stride);
                var landmarks = new List<Landmark>(NativeFace.LandmarkCount);
                for (int k = 0; k < NativeFace.LandmarkCount; k++)
                    landmarks.Add(new Landmark(nf.LandmarksX[k], nf.LandmarksY[k]));

                faces[i] = new Face(nf.X, nf.Y, nf.Width, nf.Height, nf.LivenessScore, landmarks);
            }
            return faces;
        }
        finally
        {
            if (facesPtr != IntPtr.Zero)
                Native.FreeFaces(facesPtr, count);
        }
    }

    /// <summary>
    /// Extract a biometric template for a specific detected face.
    /// </summary>
    public byte[] ExtractTemplate(byte[] image, Face face)
    {
        EnsureReady();
        if (image is null || image.Length == 0)
            throw new ArgumentException("Image bytes are empty.", nameof(image));
        ArgumentNullException.ThrowIfNull(face);

        var box = new NativeBox { X = face.X, Y = face.Y, Width = face.Width, Height = face.Height };
        var template = new byte[TemplateSize];
        int rc;
        try
        {
            rc = Native.ExtractTemplate(image, image.Length, ref box, template, template.Length);
        }
        catch (DllNotFoundException ex) { throw NativeMissing(ex); }
        catch (EntryPointNotFoundException ex) { throw EntryMissing(ex); }

        if (rc != (int)SdkStatus.SdkSuccess)
            throw new FaceSdkException($"ExtractTemplate failed with status {rc}.", ToStatus(rc));

        return template;
    }

    /// <summary>
    /// Compare two templates. Returns a similarity score in 0.0 .. 1.0.
    /// </summary>
    public float Compare(byte[] a, byte[] b)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        float score;
        int rc;
        try
        {
            rc = Native.Compare(a, a.Length, b, b.Length, out score);
        }
        catch (DllNotFoundException ex) { throw NativeMissing(ex); }
        catch (EntryPointNotFoundException ex) { throw EntryMissing(ex); }

        if (rc != (int)SdkStatus.SdkSuccess)
            throw new FaceSdkException($"Compare failed with status {rc}.", ToStatus(rc));

        return score;
    }

    private void EnsureReady()
    {
        if (!_initialized)
            throw new FaceSdkException("SDK not initialized. Call Activate() then Init().", SdkStatus.SdkInitError);
    }

    private static SdkStatus ToStatus(int rc) =>
        Enum.IsDefined(typeof(SdkStatus), rc) ? (SdkStatus)rc : SdkStatus.SdkInitError;

    private FaceSdkException NativeMissing(Exception inner) => new(
        $"FaceOnLive native library '{_libraryName}' could not be loaded. " +
        "Install the licensed SDK and set FACEONLIVE_SDK_LIB to its path. " +
        "See https://faceonlive.com/docs/.",
        SdkStatus.SdkInitError, inner);

    private FaceSdkException EntryMissing(Exception inner) => new(
        "A FaceOnLive native entrypoint was not found. The DllImport names in " +
        "FaceSdk.Native must match your licensed SDK build's exported symbols.",
        SdkStatus.SdkInitError, inner);

    public void Dispose()
    {
        if (_initialized)
        {
            try { Native.Release(); } catch { /* best effort */ }
            _initialized = false;
        }
    }

    // ── Native interop layout ────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBox
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFace
    {
        public const int LandmarkCount = 5;

        public int X;
        public int Y;
        public int Width;
        public int Height;
        public float LivenessScore;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = LandmarkCount)]
        public float[] LandmarksX;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = LandmarkCount)]
        public float[] LandmarksY;
    }

    /// <summary>
    /// P/Invoke declarations — THE binding seam to the licensed native engine.
    /// Nothing here is resolved until the method is first called at runtime.
    /// </summary>
    private static class Native
    {
        // Import name; remapped to FACEONLIVE_SDK_LIB via the DllImportResolver.
        internal const string Lib = "libfaceonlive";

        [DllImport(Lib, EntryPoint = "FSDK_Activate", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        internal static extern int Activate(string license, int machineType);

        [DllImport(Lib, EntryPoint = "FSDK_Init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Init();

        [DllImport(Lib, EntryPoint = "FSDK_Release", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Release();

        [DllImport(Lib, EntryPoint = "FSDK_DetectFaces", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int DetectFaces(byte[] image, int imageLen, out IntPtr faces, out int count);

        [DllImport(Lib, EntryPoint = "FSDK_FreeFaces", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FreeFaces(IntPtr faces, int count);

        [DllImport(Lib, EntryPoint = "FSDK_ExtractTemplate", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ExtractTemplate(byte[] image, int imageLen, ref NativeBox box, byte[] template, int templateLen);

        [DllImport(Lib, EntryPoint = "FSDK_Compare", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Compare(byte[] a, int aLen, byte[] b, int bLen, out float score);
    }
}
