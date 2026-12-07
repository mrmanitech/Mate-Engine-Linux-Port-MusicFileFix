using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using LLMUnity;
using Image = UnityEngine.UI.Image;

namespace LLMUnitySamples
{
    struct BubbleUI
    {
        public Sprite sprite;
        public Font font;
        public int fontSize;
        public Color fontColor;
        public Color bubbleColor;
        public float bottomPosition;
        public float leftPosition;
        public float textPadding;
        public float bubbleOffset;
        public float bubbleWidth;
        public float bubbleHeight;
    }

    public class RectTransformResizeHandler : MonoBehaviour
    {
        EmptyCallback callback;

        public void SetCallBack(EmptyCallback callback)
        {
            this.callback = callback;
        }

        void OnRectTransformDimensionsChange()
        {
            callback?.Invoke();
        }
    }

    // MateEngine (Linux port) chat readability fix, shared by ChatOllama and ChatBot.
    //
    // The chat history lives in a ScrollRect whose Viewport has a RectMask2D, but the mask never
    // clipped anything, so long replies ran off the top of the screen:
    //  - every bubble has its own Canvas with overrideSorting (to draw the text over its
    //    background), and RectMask2D ignores sort-override canvases by design;
    //  - the scene's bubble materials use a custom screen-space fade shader without RectMask2D
    //    support, whose fade bands also come out upside-down on Vulkan (dimming the top third of
    //    the screen and the last line of the newest reply).
    // So the bubbles get Unity's default UI material (which supports rect clipping) and
    // ChatViewClipper does the viewport's clipping by hand.
    static class ChatReadability
    {
        // Same shades the old materials produced, but solid so text stays readable on any wallpaper.
        static readonly Color AiBubbleColor = new Color(0.165f, 0.165f, 0.165f, 0.97f);
        static readonly Color PlayerBubbleColor = new Color(0.965f, 0.965f, 0.965f, 0.97f);

        // Call from the chat's Start. Returns the chat's ScrollRect (looked up if not assigned).
        // chatPanel is the whole chat (history + input box), kept on screen; bubblePadding is how
        // far a bubble's background reaches past its text.
        public static ScrollRect SetupChatView(Transform chatContainer, ScrollRect scrollRect, Transform chatPanel, float bubblePadding)
        {
            if (chatContainer == null) return scrollRect;
            if (scrollRect == null) scrollRect = chatContainer.GetComponentInParent<ScrollRect>();

            RectTransform content = chatContainer as RectTransform;
            if (scrollRect != null && content != null)
            {
                RectTransform viewport = scrollRect.viewport != null ? scrollRect.viewport : (RectTransform)scrollRect.transform;
                ChatViewClipper clipper = viewport.GetComponent<ChatViewClipper>();
                if (clipper == null) clipper = viewport.gameObject.AddComponent<ChatViewClipper>();
                clipper.viewport = viewport;
                clipper.content = content;
                clipper.panel = chatPanel as RectTransform;
                clipper.padding = Mathf.Max(0f, bubblePadding);
            }

            // The scene colours **bold**, *italic*, ~~strike~~ and headings dark blue (#4773A6),
            // which is unreadable on the dark AI bubbles. Keep the bubble's own text colour instead.
            // The converter re-renders every chat text from its raw copy, so this also fixes
            // bubbles that are already on screen.
            MarkdownTextAutoConverter markdown = chatContainer.GetComponentInParent<MarkdownTextAutoConverter>();
            if (markdown != null)
            {
                markdown.enableBoldColor = false;
                markdown.enableItalicColor = false;
                markdown.enableStrikeColor = false;
                markdown.enableHeadingColors = false;
            }
            return scrollRect;
        }

        // Call for every chat history bubble, in place of assigning the scene's fade materials.
        public static void StyleBubble(Bubble bubble, bool isPlayerMessage)
        {
            RectTransform rect = bubble.GetRectTransform();
            Image image = rect.GetComponentInChildren<Image>(true);
            if (image != null)
            {
                image.material = null;
                image.color = isPlayerMessage ? PlayerBubbleColor : AiBubbleColor;
            }
            Text text = rect.GetComponentInChildren<Text>(true);
            if (text != null) text.material = null;
        }
    }

    // Clips everything under `content` to the vertical extent of `viewport` (plus `padding`, so
    // the backgrounds of the first and last bubble aren't cut), and culls what is fully outside it,
    // through the same IClipper hook RectMask2D uses (it runs after layout and after every
    // LateUpdate, just before the UI is drawn). Horizontally nothing is clipped: the bubbles are
    // meant to be a little wider than the viewport, lining up with the input box below.
    // It also keeps the chat on the monitor. MateEngine moves the avatar by moving its whole
    // window (as big as the screen), so the chat panel, which SwingController keeps near the head
    // inside the window, ends up off-screen with the part of the window that is off-screen.
    // Each frame, after SwingController, the panel is pushed back onto the visible part.
    public class ChatViewClipper : MonoBehaviour, IClipper
    {
        const float Unbounded = 100000f;
        const float ScreenMargin = 8f; // root-canvas units
        const float WindowQueryInterval = 0.1f; // seconds between window position queries
        const float MonitorQueryInterval = 2f;  // seconds between monitor list refreshes

        public RectTransform viewport;
        public RectTransform content;
        public RectTransform panel;
        public float padding;

        readonly List<MaskableGraphic> graphics = new List<MaskableGraphic>();
        readonly List<RectInt> monitors = new List<RectInt>();
        Canvas canvas;
        RectInt windowRect;
        bool haveWindow;
        float nextWindowQuery, nextMonitorQuery;

        // Same ClipperRegistry lifecycle as RectMask2D: Disable (not Unregister) while the registry
        // may be iterating, Unregister on destroy.
        void OnEnable()
        {
            nextWindowQuery = nextMonitorQuery = 0f; // the window may have moved while the chat was closed
            ClipperRegistry.Register(this);
        }

        void OnDisable()
        {
            ClipperRegistry.Disable(this);
        }

        void OnDestroy()
        {
            ClipperRegistry.Unregister(this);
        }

        public void PerformClipping()
        {
            if (viewport == null || content == null) return;
            if (canvas == null) canvas = viewport.GetComponentInParent<Canvas>();
            if (canvas == null) return;

            // Clip rects are in root-canvas space, as for RectMask2D.
            Transform root = canvas.rootCanvas.transform;
            Rect local = viewport.rect;
            local.yMin -= padding;
            local.yMax += padding;
            Rect box = ToRootSpace(viewport, local, root);

            RectTransform rootRect = root as RectTransform;
            if (panel != null && rootRect != null)
            {
                Rect whole = ToRootSpace(panel, panel.rect, root);
                whole = Rect.MinMaxRect(Mathf.Min(whole.xMin, box.xMin), Mathf.Min(whole.yMin, box.yMin),
                                        Mathf.Max(whole.xMax, box.xMax), Mathf.Max(whole.yMax, box.yMax));
                Rect screen = VisibleArea(rootRect.rect, whole);
                Vector2 push = new Vector2(PushInside(whole.xMin, whole.xMax, screen.xMin, screen.xMax),
                                           PushInside(whole.yMin, whole.yMax, screen.yMin, screen.yMax));
                if (push != Vector2.zero)
                {
                    panel.position += root.TransformVector(push);
                    box.position += push;
                }

                // If the chat is taller than the visible part of the window, the push above keeps
                // the input box on screen; cut the history box off at the visible top instead.
                box = Rect.MinMaxRect(box.xMin, Mathf.Max(box.yMin, screen.yMin + ScreenMargin),
                                      box.xMax, Mathf.Min(box.yMax, screen.yMax - ScreenMargin));
                if (box.height < 0f) box.height = 0f;
            }

            Rect clip = new Rect(-Unbounded, box.yMin, 2f * Unbounded, box.height);

            // Set every frame: Unity skips an unchanged clip rect natively, and nothing can stay
            // unclipped if something else resets a graphic's clipping.
            content.GetComponentsInChildren(false, graphics);
            for (int i = 0; i < graphics.Count; i++)
            {
                graphics[i].SetClipRect(clip, true);
                graphics[i].Cull(clip, true);
            }
        }

        // The part of the canvas (which covers the game window) that is on a monitor, in canvas
        // units; the monitor the chat is mostly on, if there are several. Falls back to the whole
        // canvas if the window or monitor positions aren't available.
        Rect VisibleArea(Rect canvasRect, Rect chat)
        {
            float now = Time.unscaledTime;
            if (now >= nextWindowQuery)
            {
                nextWindowQuery = now + WindowQueryInterval;
                bool refreshMonitors = now >= nextMonitorQuery || monitors.Count == 0;
                if (refreshMonitors) nextMonitorQuery = now + MonitorQueryInterval;
                // A failed query keeps the last good values instead of snapping the chat around.
                if (QueryDesktop(refreshMonitors)) haveWindow = true;
            }
            if (!haveWindow || monitors.Count == 0 || canvasRect.width <= 0f || canvasRect.height <= 0f)
                return canvasRect;

            // Desktop pixels (origin top-left, y down) per canvas unit (y up).
            float sx = windowRect.width / canvasRect.width;
            float sy = windowRect.height / canvasRect.height;
            Rect best = canvasRect;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < monitors.Count; i++)
            {
                RectInt m = monitors[i];
                Rect area = Rect.MinMaxRect(
                    Mathf.Max(canvasRect.xMin, canvasRect.xMin + (m.xMin - windowRect.x) / sx),
                    Mathf.Max(canvasRect.yMin, canvasRect.yMax - (m.yMax - windowRect.y) / sy),
                    Mathf.Min(canvasRect.xMax, canvasRect.xMin + (m.xMax - windowRect.x) / sx),
                    Mathf.Min(canvasRect.yMax, canvasRect.yMax - (m.yMin - windowRect.y) / sy));
                if (area.width <= 0f || area.height <= 0f) continue; // this monitor doesn't show the window

                float overlapW = Mathf.Min(area.xMax, chat.xMax) - Mathf.Max(area.xMin, chat.xMin);
                float overlapH = Mathf.Min(area.yMax, chat.yMax) - Mathf.Max(area.yMin, chat.yMin);
                float score = overlapW > 0f && overlapH > 0f ? overlapW * overlapH : -Vector2.Distance(area.center, chat.center);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = area;
                }
            }
            return best;
        }

        // Updates windowRect (and the monitor list if asked) from WindowManager. Returns false, and
        // leaves windowRect as it was, if the window position isn't available.
        bool QueryDesktop(bool refreshMonitors)
        {
            // This runs inside Unity's UI clipping pass: an exception here would also skip the
            // other clippers this frame, so never let one out.
            try
            {
                WindowManager wm = WindowManager.Instance;
                if (wm == null || wm.UnityWindow == System.IntPtr.Zero) return false; // window not found (yet)
                if (refreshMonitors)
                {
                    // GetAllMonitors copies a Dictionary, so it isn't called on every query.
                    Dictionary<System.IntPtr, RectInt> all = wm.GetAllMonitors();
                    monitors.Clear();
                    foreach (RectInt m in all.Values)
                        if (m.width > 0 && m.height > 0) monitors.Add(m);
                }
                if (!wm.GetWindowRect(out RectInt rect) || rect.width <= 0 || rect.height <= 0) return false;
                windowRect = rect;
                return true;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        // How far to move [min, max] to bring it inside [lo, hi] (less a margin). If it doesn't
        // fit, the bottom/left edge is aligned: that keeps the input box (bottom of the panel) on
        // screen, and the history above it is clipped to what's visible.
        static float PushInside(float min, float max, float lo, float hi)
        {
            float low = lo + ScreenMargin, high = hi - ScreenMargin;
            if (max - min >= high - low) return low - min;
            if (min < low) return low - min;
            if (max > high) return high - max;
            return 0f;
        }

        static Rect ToRootSpace(RectTransform t, Rect local, Transform root)
        {
            float xMin = float.MaxValue, yMin = float.MaxValue, xMax = float.MinValue, yMax = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                Vector3 p = root.InverseTransformPoint(t.TransformPoint(new Vector3(
                    i < 2 ? local.xMin : local.xMax, (i & 1) == 0 ? local.yMin : local.yMax, 0f)));
                xMin = Mathf.Min(xMin, p.x); xMax = Mathf.Max(xMax, p.x);
                yMin = Mathf.Min(yMin, p.y); yMax = Mathf.Max(yMax, p.y);
            }
            return Rect.MinMaxRect(xMin, yMin, xMax, yMax);
        }
    }

    class Bubble
    {
        public GameObject bubbleObject;
        protected GameObject imageObject;
        public BubbleUI bubbleUI;

        public Bubble(Transform parent, BubbleUI ui, string name, string message)
        {
            bubbleUI = ui;
            bubbleObject = CreateTextObject(parent, name, message, bubbleUI.bubbleWidth == -1, bubbleUI.bubbleHeight == -1);
            imageObject = CreateImageObject(bubbleObject.transform, "Image");
            SetBubblePosition(bubbleObject.GetComponent<RectTransform>(), imageObject.GetComponent<RectTransform>(), bubbleUI);
            SetSortingOrder(bubbleObject, imageObject);
        }

        public void SyncParentRectTransform(RectTransform rectTransform)
        {
            rectTransform.anchorMin = Vector2.zero;
            rectTransform.anchorMax = Vector2.one;
            rectTransform.pivot = new Vector2(0.5f, 0.5f);
            rectTransform.offsetMin = Vector2.zero;
            rectTransform.offsetMax = Vector2.zero;
        }

        protected GameObject CreateTextObject(Transform parent, string name, string message, bool horizontalStretch = true, bool verticalStretch = false)
        {
            // Create a child GameObject for the text
            GameObject textObject = new GameObject(name, typeof(RectTransform), typeof(Text), typeof(Canvas));
            textObject.transform.SetParent(parent);
            Text textContent = textObject.GetComponent<Text>();

            if (verticalStretch || horizontalStretch)
            {
                ContentSizeFitter contentSizeFitter = textObject.AddComponent<ContentSizeFitter>();
                if (verticalStretch) contentSizeFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                if (horizontalStretch) contentSizeFitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            }
            // Add text and font
            textContent.text = message;
            if (bubbleUI.font != null)
                textContent.font = bubbleUI.font;
            textContent.fontSize = bubbleUI.fontSize;
            textContent.color = bubbleUI.fontColor;
            return textObject;
        }

        protected GameObject CreateImageObject(Transform parent, string name)
        {
            GameObject imageObject = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Canvas));
            imageObject.transform.SetParent(parent);
            RectTransform imageRectTransform = imageObject.GetComponent<RectTransform>();
            Image bubbleImage = imageObject.GetComponent<Image>();

            bubbleImage.type = Image.Type.Sliced;
            bubbleImage.sprite = bubbleUI.sprite;
            bubbleImage.color = bubbleUI.bubbleColor;
            return imageObject;
        }

        void SetBubblePosition(RectTransform bubbleRectTransform, RectTransform imageRectTransform, BubbleUI bubbleUI)
        {
            // Set the position of the new bubble at the bottom
            bubbleRectTransform.pivot = new Vector2(bubbleUI.leftPosition, bubbleUI.bottomPosition);
            bubbleRectTransform.anchorMin = new Vector2(bubbleUI.leftPosition, bubbleUI.bottomPosition);
            bubbleRectTransform.anchorMax = new Vector2(bubbleUI.leftPosition, bubbleUI.bottomPosition);
            bubbleRectTransform.localScale = Vector3.one;
            Vector2 anchoredPosition = new Vector2(bubbleUI.bubbleOffset + bubbleUI.textPadding, bubbleUI.bubbleOffset + bubbleUI.textPadding);
            if (bubbleUI.leftPosition == 1) anchoredPosition.x *= -1;
            if (bubbleUI.bottomPosition == 1) anchoredPosition.y *= -1;
            bubbleRectTransform.anchoredPosition = anchoredPosition;

            float width = bubbleUI.bubbleWidth == -1 ? bubbleRectTransform.sizeDelta.x : bubbleUI.bubbleWidth;
            float height = bubbleUI.bubbleHeight == -1 ? bubbleRectTransform.sizeDelta.y : bubbleUI.bubbleHeight;
            bubbleRectTransform.sizeDelta = new Vector2(width - 2 * bubbleUI.textPadding, height - 2 * bubbleUI.textPadding);
            SyncParentRectTransform(imageRectTransform);
            imageRectTransform.offsetMin = new Vector2(-bubbleUI.textPadding, -bubbleUI.textPadding);
            imageRectTransform.offsetMax = new Vector2(bubbleUI.textPadding, bubbleUI.textPadding);
        }

        void SetSortingOrder(GameObject bubbleObject, GameObject imageObject)
        {
            // Set the sorting order to make bubbleObject render behind textObject
            Canvas bubbleCanvas = bubbleObject.GetComponent<Canvas>();
            bubbleCanvas.overrideSorting = true;
            bubbleCanvas.sortingOrder = 2;
            Canvas imageCanvas = imageObject.GetComponent<Canvas>();
            imageCanvas.overrideSorting = true;
            imageCanvas.sortingOrder = 1;
        }

        public void OnResize(EmptyCallback callback)
        {
            RectTransformResizeHandler resizeHandler = bubbleObject.AddComponent<RectTransformResizeHandler>();
            resizeHandler.SetCallBack(callback);
        }

        public RectTransform GetRectTransform()
        {
            return bubbleObject.GetComponent<RectTransform>();
        }

        public RectTransform GetOuterRectTransform()
        {
            return imageObject.GetComponent<RectTransform>();
        }

        public Vector2 GetSize()
        {
            return bubbleObject.GetComponent<RectTransform>().sizeDelta + imageObject.GetComponent<RectTransform>().sizeDelta;
        }

        public string GetText()
        {
            return bubbleObject.GetComponent<Text>().text;
        }

        public void SetText(string text)
        {
            bubbleObject.GetComponent<Text>().text = text;
        }

        public void Destroy()
        {
            UnityEngine.Object.Destroy(bubbleObject);
        }
    }

    class InputBubble : Bubble
    {
        protected GameObject inputFieldObject;
        protected InputField inputField;
        protected GameObject placeholderObject;

        public InputBubble(Transform parent, BubbleUI ui, string name, string message, int lineHeight = 4) :
            base(parent, ui, name, emptyLines(message, lineHeight))
        {
            Text textObjext = bubbleObject.GetComponent<Text>();
            RectTransform bubbleRectTransform = bubbleObject.GetComponent<RectTransform>();
            bubbleObject.GetComponent<ContentSizeFitter>().enabled = false;
            placeholderObject = CreatePlaceholderObject(bubbleObject.transform, bubbleRectTransform, textObjext.text);
            inputFieldObject = CreateInputFieldObject(bubbleObject.transform, textObjext, placeholderObject.GetComponent<Text>());
            inputField = inputFieldObject.GetComponent<InputField>();

            // <<< Hier Orders fixen NUR für InputBubble >>>
            Canvas textCanvas = bubbleObject.GetComponent<Canvas>();
            if (textCanvas != null)
            {
                textCanvas.sortingOrder = 2;
            }

            Canvas imgCanvas = imageObject.GetComponent<Canvas>();
            if (imgCanvas != null)
            {
                imgCanvas.sortingOrder = 2;
            }
        }


        static string emptyLines(string message, int lineHeight)
        {
            string messageLines = message;
            for (int i = 0; i < lineHeight - 1; i++)
                messageLines += "\n";
            return messageLines;
        }

        GameObject CreatePlaceholderObject(Transform parent, RectTransform textRectTransform, string message)
        {
            // Create a child GameObject for the placeholder text
            GameObject placeholderObject = CreateTextObject(parent, "Placeholder", message, false, false);
            RectTransform placeholderRectTransform = placeholderObject.GetComponent<RectTransform>();
            placeholderRectTransform.sizeDelta = textRectTransform.sizeDelta;
            placeholderRectTransform.anchoredPosition = textRectTransform.anchoredPosition;
            placeholderRectTransform.localScale = Vector3.one;
            SyncParentRectTransform(placeholderRectTransform);
            return placeholderObject;
        }

        GameObject CreateInputFieldObject(Transform parent, Text textObject, Text placeholderTextObject)
        {
            GameObject inputFieldObject = new GameObject("InputField", typeof(RectTransform), typeof(InputField), typeof(Canvas));
            inputFieldObject.transform.SetParent(parent);
            inputField = inputFieldObject.GetComponent<InputField>();
            inputField.textComponent = textObject;
            inputField.placeholder = placeholderTextObject;
            inputField.interactable = true;
            inputField.lineType = InputField.LineType.MultiLineSubmit;
            inputField.shouldHideMobileInput = false;
            inputField.shouldActivateOnSelect = true;
            RectTransform inputFieldRect = inputFieldObject.GetComponent<RectTransform>();
            inputFieldRect.localScale = Vector3.one;
            SyncParentRectTransform(inputFieldRect);
            return inputFieldObject;
        }

        public void FixCaretSorting()
        {
            GameObject caret = GameObject.Find($"{inputField.name} Input Caret");
            Canvas bubbleCanvas = caret.GetComponent<Canvas>();
            if (bubbleCanvas == null)
            {
                bubbleCanvas = caret.AddComponent<Canvas>();
                bubbleCanvas.overrideSorting = true;
                bubbleCanvas.sortingOrder = 3;
            }
        }

        public void AddSubmitListener(UnityEngine.Events.UnityAction<string> onInputFieldSubmit)
        {
            inputField.onSubmit.AddListener(onInputFieldSubmit);
        }

        public void AddValueChangedListener(UnityEngine.Events.UnityAction<string> onValueChanged)
        {
            inputField.onValueChanged.AddListener(onValueChanged);
        }

        public new string GetText()
        {
            return inputField.text;
        }

        public new void SetText(string text)
        {
            inputField.text = text;
            MoveTextEnd();
        }

        public void SetPlaceHolderText(string text)
        {
            placeholderObject.GetComponent<Text>().text = text;
        }

        public bool inputFocused()
        {
            return inputField.isFocused;
        }

        public void MoveTextEnd()
        {
            inputField.MoveTextEnd(true);
        }

        public void setInteractable(bool interactable)
        {
            inputField.interactable = interactable;
        }

        public void SetSelectionColorAlpha(float alpha)
        {
            Color color = inputField.selectionColor;
            color.a = alpha;
            inputField.selectionColor = color;
        }

        public void ActivateInputField()
        {
            inputField.ActivateInputField();
            FixCaretSorting();
        }

        public void ReActivateInputField()
        {
            inputField.DeactivateInputField();
            inputField.Select();
            inputField.ActivateInputField();
        }
    }

}
