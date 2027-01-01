    static io.github.kituin.ChatImageCode.ChatImageFrame<?> original;
    static net.minecraft.util.Identifier originalId;
    static Object originalHover;
    public static int cursor(boolean horizontal) {
        return chat!=null && chat.active ? (horizontal?chat.x:chat.y):0;
    }
    static boolean registered(MinecraftClient client,net.minecraft.util.Identifier id) throws Exception {
        var manager=client.getTextureManager();
        for(Field field:manager.getClass().getDeclaredFields()){
            if(Modifier.isStatic(field.getModifiers())||!Map.class.isAssignableFrom(field.getType()))continue;
            field.setAccessible(true);
            if(field.get(manager) instanceof Map<?,?> map && map.containsKey(id) &&
                map.get(id) instanceof net.minecraft.client.texture.AbstractTexture)return true;
        }
        return false;
    }
    static void texture(MinecraftClient mc) throws Exception {
        var style=mc.inGameHud.getChatHud().getTextStyleAt(chat.x,chat.y);
        var image=ChatImageStyle.resolveHover(style.getHoverEvent());
        check(image!=null && image.getUrl().equals(value("url")),"wrong hover");
        var frame=image.getFrame();
        Object id=frame.getId();
        check(id instanceof net.minecraft.util.Identifier && registered(mc,(net.minecraft.util.Identifier)id),"texture not registered");
        d.put("resource",id.toString());
        d.put("url",image.getUrl());
        if(value("tag").equals("first")){
            original=frame;
            originalId=(net.minecraft.util.Identifier)id;
            originalHover=style.getHoverEvent();
        }
        if(value("tag").equals("restore")){
            check(original!=null && original!=frame && original.getId()==null && !registered(mc,originalId) &&
                !id.equals(originalId) && originalHover==style.getHoverEvent(),"missing eviction or wrong restored message");
            d.put("released",true);
            d.put("sameHistory",true);
        }
    }
