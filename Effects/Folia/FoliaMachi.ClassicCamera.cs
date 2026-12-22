using System;
using System.Numerics;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    private const float SubtitleReserve = .05f;
    private const float FramingLimit = .96f;
    private const float MovingFramingBlend = .15f;

    // The original elevated orbit is tied to the framing hull carried in the
    // asset. Background extensions must never enlarge this reference hull.
    private MachiCamera CreateClassicStreetCamera(float aspect, double ambientTime, float motionWeight, int focalLengthMm)
    {
        const float Degrees = MathF.PI / 180;
        float portrait = 1 - FoliaPainter.Ease((aspect - FullPortraitAspect) / (1 - FullPortraitAspect));
        Vector3 target = _fitCenter;
        // Keep the original street axes. Lower the camera until the lit interiors
        // clear their eaves, with more height over the crowded market courtyard.
        bool hasSpectrumTower = SceneId == "konbini";
        bool hasCanopyDisplay = SceneId == "station";
        float azimuth = _azimuth + Degrees * (hasSpectrumTower ? -3 : hasCanopyDisplay ? -4 : 3);
        float elevation = _elevation - Degrees * (hasSpectrumTower ? 8.5f : hasCanopyDisplay ? 7 : 5.5f);
        float dolly = 1;
        float weight = motionWeight * motionWeight * (3 - 2 * motionWeight);
        Vector3 panOffset = default;
        if (motionWeight > 0)
        {
            // A single elliptical move per set. The inward pass descends to
            // see under the canopy, then cranes out on the return journey.
            double seconds = hasSpectrumTower ? 64 : hasCanopyDisplay ? 72 : 78;
            float travel = weight * Wave(ambientTime, seconds, 0);
            float approach = weight * Wave(ambientTime, seconds, Math.PI * .5);
            azimuth += Degrees * (hasSpectrumTower ? 13 : hasCanopyDisplay ? 10 : -9) * travel;
            elevation -= Degrees * (hasCanopyDisplay ? 2.25f : 3) * approach;
            dolly -= .075f * approach;
            var panRight = new Vector3(MathF.Cos(_azimuth), 0, -MathF.Sin(_azimuth));
            panOffset = panRight * ((hasCanopyDisplay ? .62f : .32f) * travel);
            target += panOffset;
        }

        // The 43.27 mm diagonal of a 35 mm full-frame gate sets the field of view at any aspect.
        float tanHalfFov = TanHalfVerticalFov(focalLengthMm, aspect);
        float halfFov = MathF.Atan(tanHalfFov);
        float defaultHalfFov = MathF.Atan(TanHalfVerticalFov(AppSettings.MachiDefaultFocalLengthMm, aspect));
        // A wider lens adds room below the set while keeping the top edge aimed
        // into the modeled district, even at the shallowest point of the orbit.
        elevation += MathF.Max(0, halfFov - defaultHalfFov);
        (float wide, float tele) = LensWeights(focalLengthMm);
        Vector3 lyricBoardCenter = (_lyricBoardMin + _lyricBoardMax) * .5f;
        if (portrait > 0)
        {
            float boardPriority = float.Lerp(.07f, .64f, tele);
            target += (lyricBoardCenter - _fitCenter) * (portrait * boardPriority);
        }
        Vector3 back = OrbitDirection(azimuth, elevation);
        Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, back));
        Vector3 up = Vector3.Cross(back, right);
        if (hasSpectrumTower)
        {
            target += up * (.52f * tele * (1 - portrait));
        }
        float narrow = 1 - FoliaPainter.Ease((aspect - FullPortraitAspect) / (1.5f - FullPortraitAspect));
        if (narrow > 0)
        {
            // Center narrow crops on the full billboard span using the static heading
            // while preserving camera pan parallax and keeping telephoto framing symmetric.
            float baseAzimuth = _azimuth + Degrees * (hasSpectrumTower ? -3 : hasCanopyDisplay ? -4 : 3);
            Vector3 baseRight = Vector3.Cross(Vector3.UnitY, OrbitDirection(baseAzimuth, 0));
            float signMid = BillboardLateralMidpoint(target - panOffset, baseRight);
            target += right * (signMid * narrow);
        }

        // Fit the wide end to the actual portrait view. Increase the dolly distance
        // more slowly than the focal length so a longer lens can frame a detail.
        float framingTanHalfFov = TanHalfVerticalFov(MathF.Sqrt(AppSettings.MachiDefaultFocalLengthMm * focalLengthMm), aspect);
        if (portrait > 0)
            framingTanHalfFov = float.Lerp(framingTanHalfFov,
                TanHalfVerticalFov(MathF.Sqrt(AppSettings.MachiMinimumFocalLengthMm * focalLengthMm), aspect), portrait);
        float reserve = float.Lerp(SubtitleReserve, .025f, portrait);
        float verticalFill = float.Lerp(FramingLimit, .84f, portrait);
        float horizontalFill = float.Lerp(FramingLimit, .89f, portrait);
        float zoom = float.Lerp(_zoom, 1, portrait);
        float verticalFit = 1 / (framingTanHalfFov * (verticalFill - reserve) * zoom);
        float horizontalFit = portrait == 0 ? verticalFit / aspect
            : 1 / (framingTanHalfFov * float.Lerp(FramingLimit - SubtitleReserve, .89f, portrait) * zoom * aspect);
        float horizontalLimit = 1 / (framingTanHalfFov * horizontalFill * aspect);
        float minimumDistance = Near;
        float baselineDistance = Near;
        float blend = MovingFramingBlend * weight;
        Span<float> constraints = blend > 0 ? stackalloc float[3 * _framingPoints.Length + 2] : [];
        int constraintCount = 0;
        foreach (ref readonly FramingPoint point in _framingPoints.AsSpan())
        {
            Vector3 offset = point.World - target;
            var current = new Vector3(Vector3.Dot(offset, right), Vector3.Dot(offset, up), Vector3.Dot(offset, back));
            Vector3 authored = portrait == 0 ? point.Authored : Vector3.Lerp(point.Authored, current, portrait);
            float fitted = authored.Z + MathF.Max(MathF.Abs(authored.X) * horizontalFit, MathF.Abs(authored.Y) * verticalFit);
            baselineDistance = MathF.Max(baselineDistance, fitted);
            if (point.World.Y <= 0) continue;

            float y = current.Y / framingTanHalfFov;
            float horizontal = current.Z + MathF.Abs(current.X) * horizontalLimit;
            float top = (current.Z * verticalFill + y) / (verticalFill - reserve);
            float bottom = (current.Z * verticalFill - y) / (verticalFill + reserve);
            minimumDistance = MathF.Max(minimumDistance, MathF.Max(horizontal, MathF.Max(top, bottom)));
            if (blend > 0)
            {
                constraints[constraintCount++] = horizontal;
                constraints[constraintCount++] = top;
                constraints[constraintCount++] = bottom;
            }
        }

        float authoredDistance = baselineDistance * dolly;
        float distance = MathF.Max(authoredDistance, minimumDistance);
        if (blend > 0)
        {
            constraints[constraintCount++] = authoredDistance;
            constraints[constraintCount++] = Near;
            // Smooth the winning constraint as the camera moves. Referencing the exact
            // maximum keeps each exponential in range and the result keeps all margins.
            // Even together, terms below this cutoff are smaller than float precision.
            float cutoff = distance - 24 * blend;
            float sum = 0;
            foreach (float constraint in constraints[..constraintCount])
                if (constraint >= cutoff)
                    sum += MathF.Exp((constraint - distance) / blend);
            distance += blend * MathF.Log(sum);
        }
        if (portrait > 0)
        {
            // Keep the physical screen inside the portrait at long focal lengths, including during the orbit.
            float boardHorizontalLimit = 1 / (tanHalfFov * float.Lerp(1.15f, .84f, portrait) * aspect);
            float boardVerticalFill = float.Lerp(1.15f, .75f, portrait);
            float boardDistance = distance;
            for (int corner = 0; corner < 8; corner++)
            {
                var point = new Vector3((corner & 1) == 0 ? _lyricBoardMin.X : _lyricBoardMax.X,
                    (corner & 2) == 0 ? _lyricBoardMin.Y : _lyricBoardMax.Y,
                    (corner & 4) == 0 ? _lyricBoardMin.Z : _lyricBoardMax.Z);
                Vector3 offset = point - target;
                float z = Vector3.Dot(offset, back);
                float y = Vector3.Dot(offset, up) / tanHalfFov;
                float horizontal = z + MathF.Abs(Vector3.Dot(offset, right)) * boardHorizontalLimit;
                float top = (z * boardVerticalFill + y) / (boardVerticalFill - reserve);
                float bottom = (z * boardVerticalFill - y) / (boardVerticalFill + reserve);
                boardDistance = MathF.Max(boardDistance, MathF.Max(horizontal, MathF.Max(top, bottom)));
            }
            // Extremely narrow windows can run out of depth before the entire set fits.
            distance = MathF.Min(float.Lerp(distance, boardDistance, portrait), Far - 20);
        }
        {
            // Fit the physical displays and billboards against the final focal length,
            // which can frame a tighter shot than the district fit above.
            const float edgeLimit = .94f;
            float horizontal = 1 / (tanHalfFov * edgeLimit * aspect);
            float upper = edgeLimit - reserve;
            float lower = edgeLimit + reserve;
            float displayDistance = Near;
            if (hasSpectrumTower)
            {
                FitDisplayCorner(SpectrumDisplay.TowerA);
                FitDisplayCorner(SpectrumDisplay.TowerB);
                FitDisplayCorner(SpectrumDisplay.TowerC);
                FitDisplayCorner(SpectrumDisplay.TowerA with { Y = SpectrumDisplay.TowerTop });
                FitDisplayCorner(SpectrumDisplay.TowerB with { Y = SpectrumDisplay.TowerTop });
                FitDisplayCorner(SpectrumDisplay.TowerC with { Y = SpectrumDisplay.TowerTop });
            }
            else if (hasCanopyDisplay)
            {
                Vector3 canopy = SpectrumDisplay.StationCenter;
                Vector3 half = SpectrumDisplay.StationSize * .5f;
                for (int corner = 0; corner < 4; corner++)
                    FitDisplayCorner(canopy + new Vector3((corner & 1) == 0 ? -half.X : half.X,
                        (corner & 2) == 0 ? -half.Y : half.Y, 0));
                FitDisplayBounds(_lyricBoardMin, _lyricBoardMax);
                // The outer taxi can leave a tall frame on the telephoto end of the orbit.
                if (float.IsFinite(_translationMin.X))
                    FitDisplayBounds(_translationMin, _translationMax);
            }
            else
            {
                foreach (ref readonly Vector3 point in _coreDisplayPoints.AsSpan())
                    FitDisplayCorner(point);
            }
            float signLimit = wide > 0 ? float.Lerp(.92f, .80f, wide) : float.Lerp(.92f, 1.15f, tele);
            float signHorizontal = 1 / (tanHalfFov * signLimit * aspect);
            float leftSign = Near, rightSign = Near;
            foreach (ref readonly Vector3 point in _billboardPoints.AsSpan())
            {
                Vector3 offset = point - target;
                float depth = Vector3.Dot(offset, back);
                float lateral = Vector3.Dot(offset, right);
                leftSign = MathF.Max(leftSign, depth - lateral * signHorizontal);
                rightSign = MathF.Max(rightSign, depth + lateral * signHorizontal);
            }
            displayDistance = MathF.Max(displayDistance, SmoothMax(leftSign, rightSign, .4f));
            // A quadratic transition avoids a visible change in dolly velocity
            // where the display first meets the framing constraint.
            distance = MathF.Min(SmoothMax(distance, displayDistance, .4f), Far - 20);

            void FitDisplayBounds(Vector3 min, Vector3 max)
            {
                for (int i = 0; i < 8; i++)
                    FitDisplayCorner(new Vector3((i & 1) == 0 ? min.X : max.X,
                        (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z));
            }

            void FitDisplayCorner(Vector3 corner)
            {
                Vector3 offset = corner - target;
                float depth = Vector3.Dot(offset, back);
                float y = Vector3.Dot(offset, up) / tanHalfFov;
                float side = MathF.Abs(Vector3.Dot(offset, right)) * horizontal;
                float top = (depth * edgeLimit + y) / upper;
                float bottom = (depth * edgeLimit - y) / lower;
                displayDistance = MathF.Max(displayDistance, MathF.Max(depth + side, MathF.Max(top, bottom)));
            }
        }
        // Lower the optical axis so the set sits slightly above the subtitle area.
        Vector3 lookAt = target - up * (distance * tanHalfFov * reserve);
        Vector3 eye = lookAt + back * distance;
        float focusDistance = float.Lerp(distance, Vector3.Dot(eye - lyricBoardCenter, back), float.Lerp(.48f, 1, portrait));
        return BuildCamera(eye, lookAt, aspect, halfFov, focusDistance);
    }
}
