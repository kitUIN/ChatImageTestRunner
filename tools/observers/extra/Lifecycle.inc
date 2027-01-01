
    private static int session = 1;
    private static int switchDelay;
    private static boolean opening;
    private static SoloWire previousWire;
    private static io.github.kituin.chatimage.paste.DraftController previousEditor;
    private static @KEYTYPE@ configKey;
    private static Object settingsScreen;
    private static String worldProof() { return session == 1 ? "world" : "world"+session; }

    private static void settingsStep(@MC@ mc) throws Exception {
        if (@PHASE@ == 0) {
            @OPEN@(null);
            @BIND@
            @DATA@.put("key",configKey.@KEYNAME@());
            @PRESS@
            @PHASE@=101; @AGE@=0;
        } else if (@PHASE@==101 && @AGE@>=8) {
            if (!(@SCREEN@ instanceof io.github.kituin.chatimage.gui.ConfigScreen) || configKey.@CONSUME@())
                throw new IllegalStateException("Settings shortcut was not handled exactly once");
            settingsScreen = @SCREEN@;
            snap(mc,@SEQ@+"-config");
            @PHASE@=102; @AGE@=0;
        } else if (@PHASE@==102 && @AGE@>=8) {
            if (@SCREEN@ != settingsScreen) throw new IllegalStateException("Duplicate settings screen");
            @DATA@.put("opened",1);
            if (!cmd.get("edit").getAsBoolean()) {
                @OPEN@(null);
                @DONE@(mc);
                return;
            }
            boolean clicked=false;
            for (Object widget : @SETTINGS_CHILDREN@) {
                if (!(widget instanceof @BUTTONCLASS@)) continue;
                @BUTTONCLASS@ b = (@BUTTONCLASS@) widget;
                if (!b.getMessage().getString().equals("Image size setting")) continue;
                @PRESSBUTTON@
                clicked=true;
                break;
            }
            if (!clicked) throw new IllegalStateException("Missing size button");
            @PHASE@=103; @AGE@=0;
        } else if (@PHASE@>=103 && @PHASE@<=105 && @AGE@>=8) {
            if (!(@SCREEN@ instanceof io.github.kituin.chatimage.gui.LimitPaddingScreen))
                throw new IllegalStateException("Wrong settings page");
            boolean moved=false;
            int full = mc.getWindow().@WIDTH@(), want = @PHASE@==103 ? 1 : @PHASE@==104 ? full : 96;
            for (Object obj : @SETTINGS_CHILDREN@) {
                if (!(obj instanceof io.github.kituin.chatimage.widget.SettingSliderWidget)) continue;
                io.github.kituin.chatimage.widget.SettingSliderWidget slider =
                        (io.github.kituin.chatimage.widget.SettingSliderWidget)obj;
                if (!slider.getMessage().getString().contains("Horizontal Length Limit")) continue;
                double x = @SLIDERX@ + 4 + (slider.getWidth()-8) * ((want-1.0)/(full-1));
                double y = @SLIDERY@ + 10;
                @SLIDECONTROL@
                moved = true;
                break;
            }
            int saved = io.github.kituin.ChatImageCode.ChatImageConfig.loadConfig().limitWidth;
            if (!moved || saved != want || config().limitWidth != want)
                throw new IllegalStateException("Slider or saved width differs at "+want);
            @DATA@.put("setting"+@PHASE@,Arrays.asList(want,config().limitWidth,saved));
            ++@PHASE@; @AGE@=0;
        } else if (@PHASE@==106 && @AGE@>=8) {
            snap(mc,@SEQ@+"-saved");
            @OPEN@(null);
            @DONE@(mc);
        }
    }

    // Leave the actual integrated server and wait for the title screen and the old connection's disposal.
    private static void worldStep(@MC@ mc) throws Exception {
        if (@PHASE@ == 0) {
            previousWire=SoloWire.active;
            previousEditor=((io.github.kituin.chatimage.paste.ChatDraft)(Object)chat).chatimage$controller();
            @DATA@.put("left",@WORLDNAME@);
            @DATA@.put("pendingHeld",previousWire.waiting());
            @OPEN@(null);
            @DISCONNECT@
            @OPEN@(new @TITLE@());
            opening=true; entered=false; switchDelay=0;
            @PHASE@=111;
        } else if (@PHASE@==111) {
            if (SoloWire.active==previousWire || io.github.kituin.ChatImageCode.protocol.V2.session()==null) return;
            String url=cmd.get("url").getAsString();
            @DATA@.put("session",session);
            @DATA@.put("world",@WORLDNAME@);
            @DATA@.put("priorDraftGone",!previousEditor.cancelPending());
            @DATA@.put("priorApprovalGone",!io.github.kituin.ChatImageCode.ClientStorage.ContainNsfw(url));
            @DATA@.put("priorImageGone",io.github.kituin.ChatImageCode.ClientStorage.getImage(url)==null);
            chat = new @PROBE@(); @OPEN@(chat);
            @EDIT@ edit=(@EDIT@)chat.getFocused();
            if (!edit.@GET@().isEmpty()) throw new IllegalStateException("Stale edit after join");
            edit.@SET@("fresh-"+session);
            if (previousWire.waiting()) previousWire.deliver();
            @PHASE@=112; @AGE@=0;
        } else if (@PHASE@==112 && @AGE@>=16) {
            @DATA@.put("fresh",((@EDIT@)chat.getFocused()).@GET@());
            snap(mc,@SEQ@+"-fresh");
            @DONE@(mc);
        }
    }

    private static boolean transition(@MC@ mc) throws Exception {
        if (!opening) return false;
        if (!(@SCREEN@ instanceof @TITLE@) || mc.player!=null || @CONNECTION@!=null || ++switchDelay<16) return true;
        opening=false;
        session++;
        if (cmd.get("reopen").getAsBoolean()) {
            @REOPEN@
        } else {
            @WORLDNAME@ = "CI-World-" + System.getProperty("chatimage.test.run") + "-2";
            launch(mc);
        }
        return true;
    }

