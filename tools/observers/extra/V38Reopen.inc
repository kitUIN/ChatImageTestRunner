
    private static Object reopenScreen;
    private static int reopenAge, reopenScreens;
    private static boolean reopenConfirmed;

    // Only the same-world return can produce Forge 44's experimental-world confirmation.
    private static boolean observeReopen(Minecraft mc) throws IOException {
        if (step != 111 || session != 2 || entered || mc.player != null || mc.level != null ||
                mc.screen == null || mc.getOverlay() != null || mc.getConnection() != null) return false;
        if (mc.screen != reopenScreen) {
            reopenScreen = mc.screen;
            reopenAge = 0;
            event("REOPEN_SCREEN", mc.screen.getClass().getName());
        }
        if (++reopenAge != 12) return false;
        if (reopenScreens < 4) snap(mc, "reopen-" + (++reopenScreens));
        if (mc.screen.getClass() != net.minecraft.client.gui.screens.ConfirmScreen.class) return false;
        require(!reopenConfirmed && "world".equals(cmd.get("op").getAsString()) &&
                cmd.get("reopen").getAsBoolean() && WORLD.equals(result.get("left")) &&
                WORLD.equals("CI-World-" + System.getProperty("chatimage.test.run")) &&
                previousWire != null && previousWire.waiting(), "Unexpected rejoin confirmation");
        require(mc.screen.getTitle().equals(net.minecraft.network.chat.Component.translatable(
                "selectWorld.backupQuestion.experimental")), "Unexpected world warning");
        net.minecraft.client.gui.components.Button proceed = null;
        int cancels = 0;
        for (Object child : mc.screen.children()) {
            if (!(child instanceof net.minecraft.client.gui.components.Button button)) continue;
            require(button.active && button.visible, "Inactive rejoin button");
            if (button.getMessage().equals(net.minecraft.network.chat.CommonComponents.GUI_CANCEL)) {
                ++cancels;
            } else {
                require(proceed == null && button.getMessage().equals(
                        net.minecraft.network.chat.CommonComponents.GUI_PROCEED), "Unexpected rejoin button");
                proceed = button;
            }
        }
        require(proceed != null && cancels == 1, "Missing rejoin controls");
        snap(mc, "reopen-confirm");
        reopenConfirmed = true;
        event("REOPEN_CONFIRM", WORLD);
        require(mc.screen.mouseClicked(proceed.getX() + proceed.getWidth() / 2.0,
                proceed.getY() + proceed.getHeight() / 2.0, 0), "Rejoin click missed");
        return true;
    }
