using Arch.Core;
using Arch.Core.Extensions;
using Coocoo3D.Components;
using Coocoo3D.Core;
using Coocoo3D.Present;
using Coocoo3D.UI;
using ImGuiNET;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Numerics;

namespace Coocoo3D.Extensions.UI;

[Export(typeof(IWindow))]
[Export(typeof(IEditorAccess))]
[ExportMetadata("MenuItem", "时间轴")]
public class TimelineWindow : IWindow, IEditorAccess
{
    public GameDriverContext gameDriverContext;

    public GameDriver gameDriver;

    public EditorContext editorContext;

    public World world;

    public string Title { get => "时间轴"; }

    const float c_framePerSecond = 30;
    const float c_rulerHeight = 20;

    static readonly float[] c_tickSteps = { 1, 2, 5, 10, 15, 30, 60, 150, 300, 600, 900, 1800, 3600 };

    static uint Col(byte r, byte g, byte b) => 0xff000000u | ((uint)b << 16) | ((uint)g << 8) | r;

    static readonly uint c_backgroundCol = Col(30, 30, 30);
    static readonly uint c_rulerCol = Col(45, 45, 45);
    static readonly uint c_laneCol = Col(35, 35, 35);
    static readonly uint c_gridCol = Col(60, 60, 60);
    static readonly uint c_textCol = Col(190, 190, 190);
    static readonly uint c_boneCol = Col(96, 170, 255);
    static readonly uint c_morphCol = Col(110, 210, 110);
    static readonly uint c_ikCol = Col(240, 200, 90);
    static readonly uint c_cameraCol = Col(230, 130, 220);
    static readonly uint c_playheadCol = Col(240, 80, 80);
    static readonly uint c_borderCol = Col(80, 80, 80);

    float viewStartFrame;
    float viewEndFrame = 30;
    bool viewInitialized;
    float frameInput;

    MMDMotion cachedMotion;
    CameraMotion cachedCameraMotion;
    List<int> boneFrames = new();
    List<int> morphFrames = new();
    List<int> ikFrames = new();
    List<int> cameraFrames = new();
    float cachedMaxFrame = 30;

    QueryDescription aniQuery = new QueryDescription().WithAll<AnimationStateComponent>();

    public void OnGUI()
    {
        UpdateKeyframeCache();

        bool playing = gameDriverContext.Playing;
        if (ImGui.Button(playing ? "播放中" : "播放"))
        {
            gameDriverContext.Playing = true;
            gameDriverContext.PlaySpeed = 1.0f;
            gameDriverContext.RequireRender(false);
        }
        ImGui.SameLine();
        if (ImGui.Button("暂停"))
        {
            gameDriverContext.Playing = false;
        }
        ImGui.SameLine();
        if (ImGui.Button("停止"))
        {
            gameDriver.ToPlayMode();
            gameDriverContext.Playing = false;
            SetTime(0);
        }
        ImGui.SameLine();
        if (ImGui.Button("回到开头"))
        {
            SetTime(0);
        }
        ImGui.SameLine();
        if (ImGui.Button("缩小"))
        {
            Zoom(2.0f, (viewStartFrame + viewEndFrame) * 0.5f);
        }
        ImGui.SameLine();
        if (ImGui.Button("放大"))
        {
            Zoom(0.5f, (viewStartFrame + viewEndFrame) * 0.5f);
        }
        ImGui.SameLine();
        if (ImGui.Button("适应"))
        {
            FitAll();
        }

        float time = CurrentTime();
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputFloat("帧", ref frameInput, 1.0f, 10.0f, "%.2f"))
        {
            SetTime(Math.Clamp(frameInput, 0, cachedMaxFrame) / c_framePerSecond);
        }
        if (!ImGui.IsItemActive())
            frameInput = time * c_framePerSecond;
        ImGui.SameLine();
        ImGui.Text(string.Format("时间: {0:F2}秒  (滚轮缩放 Shift+滚轮/中键平移 拖动改变进度)", time));

        DrawTimeline();
    }

    void DrawTimeline()
    {
        if (!viewInitialized)
        {
            viewInitialized = true;
            FitAll();
        }
        Vector2 origin = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        if (width < 40)
            return;
        float availHeight = ImGui.GetContentRegionAvail().Y;
        float laneHeight = Math.Clamp((availHeight - c_rulerHeight) / 4, 12, 30);
        float trackHeight = c_rulerHeight + laneHeight * 4;

        var drawList = ImGui.GetWindowDrawList();
        ImGui.InvisibleButton("timeline", new Vector2(width, trackHeight));
        bool hovered = ImGui.IsItemHovered();
        Vector2 mousePos = ImGui.GetIO().MousePos;
        float pxPerFrame = width / (viewEndFrame - viewStartFrame);

        if (hovered)
        {
            float wheel = ImGui.GetIO().MouseWheel;
            if (wheel != 0)
            {
                if (ImGui.GetIO().KeyShift)
                    Pan(wheel > 0 ? -0.12f : 0.12f);
                else
                    Zoom(wheel > 0 ? 0.8f : 1.25f, XToFrame(mousePos.X));
            }
            if (ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
            {
                Pan(-ImGui.GetIO().MouseDelta.X / pxPerFrame);
            }
        }
        if (ImGui.IsItemActive())
        {
            float frame = Math.Clamp(XToFrame(mousePos.X), 0, cachedMaxFrame);
            SetTime(frame / c_framePerSecond);
        }

        float hoverDistSq = 16;
        int hoverFrame = -1;
        string hoverLane = null;
        uint hoverColor = 0;
        float hoverX = 0;

        float FrameToX(float frame) => origin.X + (frame - viewStartFrame) * pxPerFrame;
        float XToFrame(float x) => (x - origin.X) / pxPerFrame + viewStartFrame;

        drawList.PushClipRect(origin, origin + new Vector2(width, trackHeight), true);

        DrawRuler(drawList, origin, width, trackHeight, pxPerFrame, FrameToX);

        DrawLane(c_rulerHeight, "骨骼", c_boneCol, boneFrames);
        DrawLane(c_rulerHeight + laneHeight, "变形", c_morphCol, morphFrames);
        DrawLane(c_rulerHeight + laneHeight * 2, "IK", c_ikCol, ikFrames);
        DrawLane(c_rulerHeight + laneHeight * 3, "镜头", c_cameraCol, cameraFrames);

        if (hoverFrame >= 0)
        {
            drawList.AddLine(new Vector2(hoverX, origin.Y + c_rulerHeight), new Vector2(hoverX, origin.Y + trackHeight), 0xffffffff, 1);
            ImGui.SetTooltip(string.Format("{0}  帧 {1}\n时间 {2:F2}秒", hoverLane, hoverFrame, hoverFrame / c_framePerSecond));
        }

        float playheadFrame = CurrentTime() * c_framePerSecond;
        if (playheadFrame >= viewStartFrame && playheadFrame <= viewEndFrame)
        {
            float x = FrameToX(playheadFrame);
            drawList.AddTriangleFilled(new Vector2(x - 4, origin.Y), new Vector2(x + 4, origin.Y), new Vector2(x, origin.Y + 7), c_playheadCol);
            drawList.AddLine(new Vector2(x, origin.Y + 2), new Vector2(x, origin.Y + trackHeight), c_playheadCol, 1.2f);
        }

        drawList.PopClipRect();
        drawList.AddRect(origin, origin + new Vector2(width, trackHeight), c_borderCol);

        void DrawRuler(ImDrawListPtr drawList, Vector2 origin, float width, float trackHeight, float pxPerFrame, Func<float, float> frameToX)
        {
            drawList.AddRectFilled(origin, new Vector2(origin.X + width, origin.Y + c_rulerHeight), c_rulerCol);
            float step = c_tickSteps[^1];
            foreach (var s in c_tickSteps)
            {
                if (s * pxPerFrame >= 70)
                {
                    step = s;
                    break;
                }
            }
            int firstTick = (int)Math.Ceiling(viewStartFrame / step);
            int lastTick = (int)(viewEndFrame / step);
            for (int i = firstTick; i <= lastTick; i++)
            {
                float frame = i * step;
                float x = frameToX(frame);
                drawList.AddLine(new Vector2(x, origin.Y + c_rulerHeight - 6), new Vector2(x, origin.Y + c_rulerHeight), c_textCol);
                drawList.AddLine(new Vector2(x, origin.Y + c_rulerHeight), new Vector2(x, origin.Y + trackHeight), c_gridCol);
                drawList.AddText(new Vector2(x + 2, origin.Y + 3), c_textCol, ((int)frame).ToString());
            }
        }

        void DrawLane(float y, string name, uint color, List<int> frames)
        {
            Vector2 min = new(origin.X, origin.Y + y);
            Vector2 max = new(origin.X + width, origin.Y + y + laneHeight);
            drawList.AddRectFilled(min, max, c_laneCol);
            drawList.PushClipRect(min, max, true);
            drawList.AddText(new Vector2(origin.X + 3, min.Y + 1), c_textCol, name);
            if (frames.Count > 0)
            {
                int startIdx = frames.BinarySearch((int)Math.Ceiling(viewStartFrame));
                if (startIdx < 0) startIdx = ~startIdx;
                int lastPixel = int.MinValue;
                for (int i = startIdx; i < frames.Count; i++)
                {
                    int frame = frames[i];
                    float x = FrameToX(frame);
                    if (x > origin.X + width)
                        break;
                    int pixel = (int)x;
                    if (pixel == lastPixel)
                        continue;
                    lastPixel = pixel;
                    drawList.AddLine(new Vector2(x, min.Y + 2), new Vector2(x, max.Y - 2), color, 1);
                    if (hovered && mousePos.Y >= min.Y && mousePos.Y <= max.Y)
                    {
                        float d = mousePos.X - x;
                        float distSq = d * d;
                        if (distSq < hoverDistSq)
                        {
                            hoverDistSq = distSq;
                            hoverFrame = frame;
                            hoverLane = name;
                            hoverColor = color;
                            hoverX = x;
                        }
                    }
                }
            }
            drawList.PopClipRect();
        }
    }

    float CurrentTime()
    {
        if (editorContext.selectedObject.IsAlive() && editorContext.selectedObject.Has<AnimationStateComponent>())
            return editorContext.selectedObject.Get<AnimationStateComponent>().Time;
        return (float)gameDriverContext.PlayTime;
    }

    void SetTime(float time)
    {
        time = MathF.Max(time, 0);
        gameDriverContext.PlayTime = time;
        world.Query(aniQuery, (ref AnimationStateComponent ani) =>
        {
            ani.Time = time;
        });
        gameDriverContext.RequireRender(true);
    }

    void Pan(float deltaFrames)
    {
        float span = viewEndFrame - viewStartFrame;
        viewStartFrame = Math.Clamp(viewStartFrame + deltaFrames, -span, MathF.Max(cachedMaxFrame, 1));
        viewEndFrame = viewStartFrame + span;
    }

    void Zoom(float factor, float anchorFrame)
    {
        viewStartFrame = anchorFrame + (viewStartFrame - anchorFrame) * factor;
        viewEndFrame = anchorFrame + (viewEndFrame - anchorFrame) * factor;
        float minSpan = 2;
        float maxSpan = MathF.Max(cachedMaxFrame * 2, 120);
        float span = viewEndFrame - viewStartFrame;
        if (span < minSpan)
        {
            viewStartFrame = anchorFrame - minSpan * 0.5f;
            viewEndFrame = anchorFrame + minSpan * 0.5f;
        }
        else if (span > maxSpan)
        {
            float scale = maxSpan / span;
            viewStartFrame = anchorFrame + (viewStartFrame - anchorFrame) * scale;
            viewEndFrame = anchorFrame + (viewEndFrame - anchorFrame) * scale;
        }
    }

    void FitAll()
    {
        viewStartFrame = 0;
        viewEndFrame = MathF.Max(cachedMaxFrame, 30);
    }

    void UpdateKeyframeCache()
    {
        MMDMotion motion = null;
        if (editorContext.selectedObject.IsAlive() && editorContext.selectedObject.Has<AnimationStateComponent>())
            motion = editorContext.selectedObject.Get<AnimationStateComponent>().motion;
        var cameraMotion = editorContext.currentChannel?.camera?.cameraMotion;

        if (motion != cachedMotion)
        {
            cachedMotion = motion;
            CollectFrames(motion?.BoneKeyFrameSet?.Values, k => k.Frame, boneFrames);
            CollectFrames(motion?.MorphKeyFrameSet?.Values, k => k.Frame, morphFrames);
            CollectFrames(motion?.IKKeyFrameSet?.Values, k => k.Frame, ikFrames);
        }
        if (cameraMotion != cachedCameraMotion)
        {
            cachedCameraMotion = cameraMotion;
            CollectFrames(cameraMotion?.cameraKeyFrames, k => k.Frame, cameraFrames);
        }

        float maxFrame = 30;
        if (boneFrames.Count > 0) maxFrame = MathF.Max(maxFrame, boneFrames[^1]);
        if (morphFrames.Count > 0) maxFrame = MathF.Max(maxFrame, morphFrames[^1]);
        if (ikFrames.Count > 0) maxFrame = MathF.Max(maxFrame, ikFrames[^1]);
        if (cameraFrames.Count > 0) maxFrame = MathF.Max(maxFrame, cameraFrames[^1]);
        cachedMaxFrame = maxFrame;
    }

    static void CollectFrames<T>(IEnumerable<List<T>> keyframeLists, Func<T, int> frameOf, List<int> frames)
    {
        frames.Clear();
        if (keyframeLists == null)
            return;
        HashSet<int> set = new();
        foreach (var list in keyframeLists)
            foreach (var keyframe in list)
                set.Add(frameOf(keyframe));
        frames.AddRange(set);
        frames.Sort();
    }

    static void CollectFrames<T>(List<T> keyframes, Func<T, int> frameOf, List<int> frames)
    {
        CollectFrames(keyframes == null ? null : new List<List<T>> { keyframes }, frameOf, frames);
    }
}
