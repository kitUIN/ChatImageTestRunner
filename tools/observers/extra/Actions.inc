
    // Each mark is recorded from a real render or from the corresponding client event.
    private static io.github.kituin.ChatImageCode.ChatImageCode matched;
    private static io.github.kituin.ChatImageCode.ChatImageFrame<?> firstFrame;
    private static Object firstTexture, firstHover, currentHover;
    private static boolean red, blue, ordinary;
    private static int markedX, markedY;

    private static io.github.kituin.ChatImageCode.ChatImageConfig config() {
        return @CONFIG@;
    }

    private static boolean textureRegistered(@MC@ client, Object id) throws Exception {
        Object manager = client.getTextureManager();
        for (Class<?> cls = manager.getClass(); cls != Object.class; cls = cls.getSuperclass()) {
            for (Field field : cls.getDeclaredFields()) {
                if (java.lang.reflect.Modifier.isStatic(field.getModifiers())
                        || !Map.class.isAssignableFrom(field.getType())) continue;
                field.setAccessible(true);
                Map<?,?> map = (Map<?,?>) field.get(manager);
                if (map != null && map.get(id) instanceof @TEXTURE@) return true;
            }
        }
        return false;
    }

    private static void inspect(@MC@ mc) throws Exception {
        io.github.kituin.ChatImageCode.ChatImageConfig cfg = config();
        @DATA@.put("limit", cfg.limitWidth);
        @DATA@.put("uri", cfg.checkImageUri);
        @DATA@.put("cq", cfg.cqCode);
        @DATA@.put("direct", cfg.nsfw);
        @DATA@.put("wallEnd", System.currentTimeMillis());
        @DATA@.put("gui", Arrays.asList(mc.getWindow().@WIDTH@(), mc.getWindow().@HEIGHT@()));
        @DATA@.put("scale", mc.getWindow().@SCALE@());
    }

    // Restrict control operations to this integrated test world and the two known recognition flags.
    private static boolean extra(@MC@ mc, String op) throws Exception {
        if ("flags".equals(op)) {
            config().checkImageUri = cmd.get("uri").getAsBoolean();
            config().cqCode = cmd.get("cq").getAsBoolean();
            @DONE@(mc);
            return true;
        }
        if ("resize".equals(op)) {
            if (@PHASE@ == 0) {
                int size = cmd.get("scale").getAsInt();
                if (size != 1 && size != 2) throw new IllegalArgumentException("GUI scale");
                @RESIZE@
                @PHASE@ = 81; @AGE@ = 0;
            } else if (@AGE@ >= 10) @DONE@(mc);
            return true;
        }
        if (!"view".equals(op)) return false;
        String action = cmd.get("mode").getAsString();
        String target = cmd.get("url").getAsString();
        if (@PHASE@ == 0) {
            matched = null;
            currentHover = null;
            red = blue = ordinary = false;
            markedX = markedY = 0;
            chat = new @PROBE@();
            @OPEN@(chat);
            if (cmd.has("display")) {
                String raw = cmd.get("display").getAsString();
                @DISPLAY@
            }
            @PHASE@ = 82;
            @AGE@ = 0;
        } else if (@PHASE@ == 82 && @AGE@ >= 10) {
            @SEARCH@
            @DATA@.put("red", red);
            @DATA@.put("blue", blue);
            @DATA@.put("plain", ordinary);
            @DATA@.put("pointer", Arrays.asList(markedX, markedY));
            @DATA@.put("matched", matched != null);
            if ("off".equals(action)) {
                if (matched != null) throw new IllegalStateException("Recognition still enabled");
                snap(mc, @SEQ@ + "-off");
                @DONE@(mc);
                return true;
            }
            if (matched == null && !ordinary) throw new IllegalStateException("Missing rendered " + action + " target");
            if (matched != null) {
                @DATA@.put("name", matched.getName());
                @DATA@.put("resolved", matched.getUrl());
            }
            @DATA@.put("hitTime", System.currentTimeMillis());
            @ACTIVATE@
            @PHASE@ = 83;
            @AGE@ = 0;
        } else if (@PHASE@ == 83 && @AGE@ >= 9) {
            if ("plain".equals(action)) {
                if (!ordinary || matched != null || chat.visible) throw new IllegalStateException("Link was replaced");
                snap(mc, @SEQ@ + "-plain");
                @DEACTIVATE@
                @DONE@(mc);
                return true;
            }
            io.github.kituin.ChatImageCode.ChatImageFrame<?> f = matched.getFrame();
            if ("bad".equals(action)) {
                if (f.getError() == null || f.getError().name().startsWith("LOADING")) return true;
                if (f.getId() != null || chat.visible) throw new IllegalStateException("Broken URL produced texture");
                @DATA@.put("failure", f.getError().name());
                snap(mc, @SEQ@ + "-bad");
                @DEACTIVATE@
                @DONE@(mc);
                return true;
            }
            if (action.startsWith("gate")) {
                if (!matched.isNsfw() || matched.canPreview(config().nsfw) || f.getId() != null || chat.visible)
                    throw new IllegalStateException("Expected blocked image");
                @DATA@.put("blocked", true);
                snap(mc, @SEQ@ + "-blocked");
                if ("gate".equals(action)) {
                    @DEACTIVATE@
                    @DONE@(mc);
                } else {
                    if (!(@CLICK@)) throw new IllegalStateException("Confirmation click missed");
                    @PHASE@ = 84; @AGE@ = 0;
                }
                return true;
            }
            if (!chat.visible || f.getId() == null || f.getWidth() <= 0) return true;
            @DATA@.put("box", Arrays.asList(chat.@LEFT@, chat.@TOP@, chat.w, chat.h));
            @DATA@.put("texture", f.getId().toString());
            @DATA@.put("canPreview", matched.canPreview(config().nsfw));
            if (action.startsWith("history")) {
                if (!textureRegistered(mc, f.getId())) throw new IllegalStateException("Unregistered image");
                if (action.equals("historyFirst")) {
                    firstTexture = f.getId(); firstFrame = f; firstHover = currentHover;
                } else {
                    @DATA@.put("released", firstFrame != null && firstFrame.getId() == null && !textureRegistered(mc, firstTexture));
                    @DATA@.put("replaced", firstFrame != f && !f.getId().equals(firstTexture));
                    @DATA@.put("sameHover", firstHover == currentHover);
                }
            }
            snap(mc, @SEQ@ + "-shown");
            @DEACTIVATE@
            @PHASE@ = 86; @AGE@ = 0;
        } else if (@PHASE@ == 84 && @AGE@ >= 8) {
            if (!(@SCREEN@ instanceof io.github.kituin.chatimage.gui.ConfirmNsfwScreen))
                throw new IllegalStateException("Missing confirmation prompt");
            snap(mc, @SEQ@ + "-prompt");
            boolean yes = action.equals("gateAccept");
            @DATA@.put("decisionTime", System.currentTimeMillis());
            @BUTTON@
            @DATA@.put("decision", yes);
            @PHASE@ = 85; @AGE@ = 0;
        } else if (@PHASE@ == 85 && @AGE@ >= 9) {
            if (@SCREEN@ != chat || matched.canPreview(config().nsfw) != action.equals("gateAccept"))
                throw new IllegalStateException("Dialog result or parent differs");
            snap(mc, @SEQ@ + "-returned");
            @DEACTIVATE@
            @DONE@(mc);
        } else if (@PHASE@ == 86 && @AGE@ >= 8) {
            snap(mc, @SEQ@ + "-away");
            @DATA@.put("returnTime", System.currentTimeMillis());
            @ACTIVATE@
            @PHASE@ = 87; @AGE@ = 0;
        } else if (@PHASE@ == 87 && @AGE@ >= 10) {
            if (matched.getFrame().getId() == null || !chat.visible) return true;
            snap(mc, @SEQ@ + "-again");
            @DEACTIVATE@
            @DONE@(mc);
        }
        return true;
    }

