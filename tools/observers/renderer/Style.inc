    static String clickValue(ClickEvent click){
        if(click==null)return "";
        return click.getValue();
    }
    static String parts(Text message){
        List<Map<String,Object>> parts=new ArrayList<>();
        message.visit((style,body)->{
            var action=style.getClickEvent();
            parts.add(Map.of("text",body,"color",style.getColor()==null?-1:style.getColor().getRgb(),
                "click",clickValue(action),"action",action==null?"":action.getAction().name()));
            return Optional.empty();
        },Style.EMPTY);
        return G.toJson(parts);
    }
    static boolean command(MinecraftClient mc, String op) throws Exception {
        if(op.equals("mode")){
            SET_MODE
            done(mc);return true;
        }
        if(!List.of("look","click","collect").contains(op))return false;
        if(!(mc.currentScreen instanceof ChatScreen screen)){
            if(age==1){
                if(mc.currentScreen!=null)mc.setScreen(null);
                var k=mc.options.chatKey.getBoundKeyTranslationKey();
                d.put("binding",k);
                KeyBinding.onKeyPressed(InputUtil.fromTranslationKey(k));
            }
            if(op.equals("click") && phase==8 && age>7){
                d.put("confirm",mc.currentScreen instanceof net.minecraft.client.gui.screen.ConfirmLinkScreen);
                snap(mc,next+"-confirm");
                if(mc.currentScreen!=null)mc.currentScreen.close();
                done(mc);return true;
            }
            check(age<50,"expected current chat screen");return true;
        }
        d.put("chatClass",screen.getClass().getName());
        if(op.equals("collect"))return false;
        if(phase==0&&age>10){
            var hud=mc.inGameHud.getChatHud();
            Map<String,Object> actions=new LinkedHashMap<>(),codes=new LinkedHashMap<>();
            for(int j=screen.height-34;j>=8;j-=2)for(int i=3;i<screen.width-2;i+=2){
                var style=hud.getTextStyleAt(i,j);if(style==null)continue;
                var click=style.getClickEvent();
                if(click!=null)actions.putIfAbsent(clickValue(click),List.of(i,j));
                LOOKUP
            }
            d.put("actions",actions);d.put("hits",codes);
            snap(mc,next+"-before");
            if(op.equals("click")){
                List<?> at=(List<?>)actions.get(value("link"));check(at!=null,"click target absent");
                int px=(Integer)at.get(0),py=(Integer)at.get(1);
                d.put("clicked",screen.mouseClicked(px,py,0));
                phase=8;age=0;return true;
            }
            done(mc);return true;
        }
        if(phase==8&&age>7){
            d.put("input",((TextFieldWidget)screen.getFocused()).getText());
            snap(mc,next+"-click");done(mc);
        }
        return true;
    }
