package chatimage.tests;

/** Per-render-thread position from ImagePreview's actual imageX, imageY and completed draw. */
public final class CaptureBox {
    private static final ThreadLocal<CaptureBox> STATE = ThreadLocal.withInitial(CaptureBox::new);
    private int x, y, width, height;
    private int phase;

    public static void begin() {
        STATE.get().phase = 1;
    }

    public static void drawn(int x, int y, int width, int height) {
        CaptureBox b = STATE.get();
        if (b.phase == 0 || b.phase == 3) return; // Outside an observer chat render.
        if (b.phase != 1 || x < 0 || y < 0 || width <= 0 || height <= 0)
            throw new IllegalStateException("Ambiguous or invalid preview bounds");
        b.x = x;
        b.y = y;
        b.width = width;
        b.height = height;
        b.phase = 2;
    }

    public static void finish() {
        CaptureBox b = STATE.get();
        if (b.phase != 1 && b.phase != 2) throw new IllegalStateException("Unpaired preview render");
        b.phase = b.phase == 2 ? 3 : 0;
    }

    public static boolean missing() { return STATE.get().phase != 3; }

    private static CaptureBox observed() {
        if (missing()) throw new IllegalStateException("No visible preview in this render");
        return STATE.get();
    }

    public static int left() { return observed().x; }
    public static int top() { return observed().y; }

    public static int width(int expected) {
        if (expected != observed().width) throw new IllegalStateException("Preview width changed");
        return expected;
    }

    public static int height(int expected) {
        if (expected != observed().height) throw new IllegalStateException("Preview height changed");
        return expected;
    }
}
