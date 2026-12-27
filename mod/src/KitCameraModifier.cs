// PZA's Camera for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.0: Meitou 0.33+'s public ModContext.AddCameraModifier(ICameraModifier) hook.
// Replaces the GameLoop.PlaceSceneCameras postfix, PhotoMode.Enter prefix/postfix, and WorldOptions.Post.PhotoDepthOfField / CinematicView reflection.
using Meitou.Modding;

namespace PZA.Camera.Meitou;

public sealed class KitCameraModifier : ICameraModifier
{
    // Run after base camera and WASD follow camera.
    public int Priority => 20;

    public void ModifyCamera(ref CameraModifierContext context)
    {
        if (context.IsPhotoModeActive || context.IsFreeCamera || context.IsCinemaActive) return;
        try
        {
            Driver.OnCameraModifier(ref context);
        }
        catch (Exception e) { Log.Exception("KitCameraModifier.ModifyCamera", e); }
    }

    public void OnPhotoModeChanged(bool active)
    {
        try
        {
            Driver.OnPhotoModeChanged(active);
        }
        catch (Exception e) { Log.Exception("KitCameraModifier.OnPhotoModeChanged", e); }
    }
}
