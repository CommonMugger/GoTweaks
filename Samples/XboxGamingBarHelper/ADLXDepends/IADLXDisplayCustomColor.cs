//------------------------------------------------------------------------------
// This repo's checked-in ADLX bindings do not currently include the native
// custom-color interface symbols that older/generated callers expect.
//
// Keep a compile-time shim here so the rest of the helper can build and fall
// back to "custom color unsupported" at runtime instead of failing the build.
//------------------------------------------------------------------------------

public class IADLXDisplayCustomColor : IADLXInterface {
  internal IADLXDisplayCustomColor(global::System.IntPtr cPtr, bool cMemoryOwn) : base(cPtr, cMemoryOwn) {
  }

  internal static global::System.Runtime.InteropServices.HandleRef getCPtr(IADLXDisplayCustomColor obj) {
    return IADLXInterface.getCPtr(obj);
  }

  internal static global::System.Runtime.InteropServices.HandleRef swigRelease(IADLXDisplayCustomColor obj) {
    return IADLXInterface.swigRelease(obj);
  }

  public new static SWIGTYPE_p_wchar_t IID() {
    return null;
  }

  public virtual ADLX_RESULT IsHueSupported(SWIGTYPE_p_bool supported) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetHueRange(ADLX_IntRange range) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetHue(SWIGTYPE_p_int currentHue) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT SetHue(int hue) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT IsSaturationSupported(SWIGTYPE_p_bool supported) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetSaturationRange(ADLX_IntRange range) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetSaturation(SWIGTYPE_p_int currentSaturation) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT SetSaturation(int saturation) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT IsBrightnessSupported(SWIGTYPE_p_bool supported) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetBrightnessRange(ADLX_IntRange range) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetBrightness(SWIGTYPE_p_int currentBrightness) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT SetBrightness(int brightness) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT IsContrastSupported(SWIGTYPE_p_bool supported) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetContrastRange(ADLX_IntRange range) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetContrast(SWIGTYPE_p_int currentContrast) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT SetContrast(int contrast) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT IsTemperatureSupported(SWIGTYPE_p_bool supported) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetTemperatureRange(ADLX_IntRange range) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT GetTemperature(SWIGTYPE_p_int currentTemperature) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }

  public virtual ADLX_RESULT SetTemperature(int temperature) {
    return ADLX_RESULT.ADLX_NOT_SUPPORTED;
  }
}
