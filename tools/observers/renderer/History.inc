            if(!(mc.currentScreen instanceof ChatScreen screen)){
                if(age==1){
                    if(mc.currentScreen!=null)mc.setScreen(null);
                    var k=mc.options.chatKey.getBoundKeyTranslationKey();
                    d.put("binding",k);KeyBinding.onKeyPressed(InputUtil.fromTranslationKey(k));
                }
                check(age<55,"chat key ignored");return;
            }
            d.put("chatClass",screen.getClass().getName());
            if(op.equals("narrow")) {
                if(age==4){
                    mc.options.getChatWidth().setValue(cmd.get("ratio").getAsDouble());
                    mc.inGameHud.getChatHud().reset();
                }
                if(age>=12){snap(mc,next+"-width");done(mc);}
                return;
            }
            if(op.equals("scroll")) {
                if(age==4)d.put("scrolled",screen.mouseScrolled(76,screen.height-70,0,cmd.get("amount").getAsDouble()));
                if(age>=15){snap(mc,next+"-scroll");done(mc);}
                return;
            }
            if(op.equals("look")){
                if(age>=12){snap(mc,next+"-before");done(mc);}
                return;
            }
            if(op.equals("search")||op.equals("clear")){
                if(age==4 && op.equals("search")){
                    long fields=screen.children().stream().filter(w->w instanceof TextFieldWidget).count();
                    if(fields<2){screen.mouseClicked(9,screen.height-28,0);screen.mouseReleased(9,screen.height-28,0);}
                }
                if(age==9 && op.equals("search")){
                    for(var widget:screen.children())if(widget instanceof TextFieldWidget e &&
                        e.getY()<screen.height-19 && e.getX()>8){
                        screen.mouseClicked(e.getX()+5,e.getY()+4,0);screen.mouseReleased(e.getX()+5,e.getY()+4,0);
                        check(screen.getFocused()==e,"search did not take focus");
                        d.put("searchField",List.of(e.getX(),e.getY(),e.getWidth(),e.getHeight()));
                    }
                    check(d.containsKey("searchField"),"no search box");
                }
                if(age==13) {
                    for(char c:value("text").toCharArray()){
                        if(op.equals("search"))screen.charTyped(c,0);
                        else screen.keyPressed(GLFW.GLFW_KEY_BACKSPACE,0,0);
                    }
                }
                if(age==24){
                    snap(mc,next+"-search");
                    String current=((TextFieldWidget)screen.getFocused()).getText();
                    if(op.equals("search")){
                        check(current.equals(value("text")),"search value differs");done(mc);return;
                    }
                    d.put("clearedValue",current);
                    screen.mouseClicked(9,screen.height-28,0);screen.mouseReleased(9,screen.height-28,0);
                }
                if(age>=35){snap(mc,next+"-cleared");done(mc);}
                return;
            }
