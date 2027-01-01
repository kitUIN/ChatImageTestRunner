        List<Map<String,Object>> visible=new ArrayList<>();
        for(Field f:hud.getClass().getDeclaredFields()){
            if(Modifier.isStatic(f.getModifiers())||!List.class.isAssignableFrom(f.getType()))continue;
            f.setAccessible(true);
            if(f.get(hud) instanceof List<?> list)for(Object obj:list)if(obj instanceof ChatHudLine.Visible line){
                StringBuilder text=new StringBuilder();
                line.content().accept((idx,style,c)->{text.appendCodePoint(c);return true;});
                visible.add(Map.of("text",text.toString()));
            }
        }
        d.put("lines",visible);d.put("chatWidth",mc.inGameHud.getChatHud().getWidth());
        if(value("op").equals("search")){
            try{
                List<?> found=(List<?>)mc.currentScreen.getClass().getMethod("getSearchResults").invoke(mc.currentScreen);
                List<String> results=new ArrayList<>();
                for(Object line:found)if(line instanceof ChatHudLine msg)results.add(msg.content().getString());
                d.put("results",results);
            }catch(NoSuchMethodException oldSearch){d.put("searchEvidence","rendered-lines");}
        }
