
    private static int beforeSend;
    private static String submitted;
    private static int priorStores;

    private static Path testFile(int n) {
        return java.nio.file.Paths.get("tmp", n == 0 ? "skip.txt" : "图 " + n + ",样本.png").toAbsolutePath();
    }

    private static void drop(@MC@ mc, int... numbers) throws Exception {
        java.util.List<Object> names = new ArrayList<>();
        for (int n : numbers) {
            Path path = testFile(n);
            if (!Files.isRegularFile(path)) throw new IllegalStateException("Drop input missing");
            names.add(@DROPNAME@);
        }
        Object mouse = mc.@MOUSE@;
        java.lang.reflect.Method m = mouse.getClass().getDeclaredMethod("@DROP@", @DROPARGS@);
        m.setAccessible(true);
        m.invoke(mouse,@DROPVALUES@);
        SoloWire.event("DROP", "files", numbers);
    }

    private static String token(int index) throws Exception {
        Object owner = ((io.github.kituin.chatimage.paste.ChatDraft)(Object)chat).chatimage$controller();
        Field f = owner.getClass().getDeclaredField("draft");
        f.setAccessible(true);
        String uri = io.github.kituin.ChatImageCode.ImageAccess.fileUri(testFile(index));
        String selected = ((io.github.kituin.ChatImageCode.ImageAccess.Draft)f.get(owner)).selectedToken(uri);
        if (selected == null) throw new IllegalStateException("Unregistered drop");
        return selected;
    }

    private static void suggest(@MC@ mc, String message) throws Exception {
        Object provider = @PROVIDER@;
        com.mojang.brigadier.CommandDispatcher<Object> dispatcher = new com.mojang.brigadier.CommandDispatcher<>();
        Object context = dispatcher.parse(message,provider).getContext().build(message);
        for (java.lang.reflect.Method candidate : provider.getClass().getDeclaredMethods()) {
            if (candidate.isBridge() || candidate.isSynthetic() || candidate.getReturnType()!=java.util.concurrent.CompletableFuture.class) continue;
            Class<?>[] args = candidate.getParameterTypes();
            if (args.length<1 || args[0]!=com.mojang.brigadier.context.CommandContext.class) continue;
            if (args.length==1) {candidate.invoke(provider,context); return;}
            if (args.length==2 && args[1]==com.mojang.brigadier.suggestion.SuggestionsBuilder.class) {
                candidate.invoke(provider,context,new com.mojang.brigadier.suggestion.SuggestionsBuilder(message,0));
                return;
            }
        }
        throw new IllegalStateException("No matching command suggestion callback");
    }

    private static void paste(@MC@ mc, String id, java.awt.datatransfer.DataFlavor flavor,
                              Object value, String fallback, boolean inside) throws Exception {
        SoloClipboard.prepare(flavor,value,fallback);
        int reads=SoloClipboard.reads, images=SoloClipboard.images;
        String received = mc.@KEYBOARD@.getClipboard();
        if (SoloClipboard.reads!=reads+1 || SoloClipboard.images!=images+(inside?1:0))
            throw new IllegalStateException("Unexpected clipboard source calls");
        if (inside) ((@EDIT@)chat.getFocused()).@INSERT@(received);
        @DATA@.put(id,Arrays.asList(SoloClipboard.reads-reads,SoloClipboard.images-images,received));
    }

    private static String repeated(char c, int count) {
        char[] letters = new char[count]; Arrays.fill(letters,c);
        return new String(letters);
    }

    private static void select(@EDIT@ edit,int pos,int anchor) {
        edit.@CURSOR@(pos);
        edit.@ANCHOR@(anchor);
    }

    private static void editStep(@MC@ mc, String mode) throws Exception {
        String run = System.getProperty("chatimage.test.run");
        String tag = run.substring(run.length()-8);
        SoloWire wire = SoloWire.active;
        if (wire == null) throw new IllegalStateException("Missing integrated connection observer");
        if (@PHASE@ == 0) {
            if (io.github.kituin.ChatImageCode.protocol.V2.session() == null) return;
            config().dragImage = true;
            config().dragUseCicode = true;
            config().autoUseFileName = false;
            SoloWire.event("BEGIN","mode",mode);
            beforeSend = wire.sends;
            priorStores = wire.stores;
            if ("clear".equals(mode)) {
                if (wire.lastRef==null) throw new IllegalStateException("No confirmed upload reference");
                @OPEN@(null);
                io.github.kituin.ChatImageCode.ClientStorage.clear();
                Path archived = java.nio.file.Paths.get(System.getenv("CHATIMAGE_EVIDENCE")).resolve("moved.bin");
                Files.move(testFile(7),archived);
                @DATA@.put("moved",SoloWire.sha(Files.readAllBytes(archived)));
                @DATA@.put("absent",!Files.exists(testFile(7)));
                @DATA@.put("uncached",!io.github.kituin.ChatImageCode.ClientStorage.ContainImage(wire.lastRef));
                @PHASE@ = 92; @AGE@ = 0;
                return;
            }
            chat = new @PROBE@();
            @OPEN@(chat);
            @PHASE@ = 90; @AGE@ = 0;
            return;
        }
        if (@PHASE@ == 90 && @AGE@ >= 6) {
            @EDIT@ edit=(@EDIT@)chat.getFocused();
            if (!edit.@GET@().isEmpty()) throw new IllegalStateException("Stale input");
            if ("cursor".equals(mode) || "selection".equals(mode)) {
                boolean slot = "selection".equals(mode);
                config().dragUseCicode = slot;
                edit.@SET@(slot ? "leftSLOTright" : "leftright");
                select(edit,slot ? 8 : 4,4);
                @DATA@.put("selection",edit.@SELECTION@());
                @DATA@.put("before",edit.@GET@());
                int a = slot ? 2 : 1, b = slot ? 1 : 2;
                drop(mc,a,0,b);
                @DATA@.put("tokens",Arrays.asList(token(a),token(b)));
                @DATA@.put("cursor",edit.@POS@());
            } else if ("text".equals(mode)) {
                edit.@SET@("prefix-");
                paste(mc,"plain",java.awt.datatransfer.DataFlavor.stringFlavor,"text-"+tag,"text-"+tag,true);
                paste(mc,"unsupported",new java.awt.datatransfer.DataFlavor(Integer.class,"number"),7,"",true);
                edit.@INSERT@("!");
            } else if ("files".equals(mode) || "bitmap".equals(mode)) {
                boolean files = "files".equals(mode);
                config().pasteImageUseCicode = files;
                edit.@SET@(mode+" ");
                if (files) paste(mc,"paste",java.awt.datatransfer.DataFlavor.javaFileListFlavor,
                        Arrays.asList(testFile(0).toFile(),testFile(1).toFile()),"wrong",true);
                else {
                    java.awt.image.BufferedImage bitmap = javax.imageio.ImageIO.read(testFile(2).toFile());
                    Path bytes = java.nio.file.Paths.get(System.getenv("CHATIMAGE_EVIDENCE")).resolve("encoded.png");
                    if (!javax.imageio.ImageIO.write(bitmap,"png",bytes.toFile())) throw new IllegalStateException("No PNG encoder");
                    paste(mc,"paste",java.awt.datatransfer.DataFlavor.imageFlavor,bitmap,"wrong",true);
                    edit.@INSERT@(" ");
                }
                edit.@INSERT@("!");
            } else if ("draft".equals(mode)) {
                suggest(mc,"/ci_control_"+tag);
                String uri=io.github.kituin.ChatImageCode.ImageAccess.fileUri(testFile(1));
                edit.@SET@("/chatimage url "+uri);
                @DATA@.put("uriSet",edit.@GET@().equals("/chatimage url "+uri));
                @TAB@
                suggest(mc,"/chatimage url "+uri);
                edit.@SET@("");
                drop(mc,1);
                String draft=edit.@GET@();
                @DATA@.put("draft",draft);
                String local="/chatimage url "+token(1);
                edit.@SET@(local);
                @TAB@
                suggest(mc,local);
                edit.@SET@(repeated('x',256-draft.length()));
                drop(mc,1);
                @DATA@.put("boundaryLength",edit.@GET@().length());
                @DATA@.put("boundary",edit.@GET@());
                edit.@SET@(repeated('x',257-draft.length()));
                drop(mc,1);
                @DATA@.put("overflow",edit.@GET@());
                String tooLong="/chatimage send \""+repeated(',',50)+"\" https://example.invalid/preview.png";
                edit.@SET@(tooLong);
                @ENTER@
                @DATA@.put("rejected",@SCREEN@ == chat && edit.@GET@().equals(tooLong));
                edit.@SET@("draft-"+tag);
                drop(mc,1);
                @DATA@.put("deleteBefore",edit.@GET@());
                select(edit,edit.@GET@().length(),14);
                edit.@INSERT@("");
            } else if ("pair".equals(mode)) {
                wire.delay(testFile(4));
                edit.@SET@("pair ");
                drop(mc,3,4);
                edit.@INSERT@("!");
            } else if ("failed".equals(mode)) {
                edit.@SET@("failed ");
                drop(mc,5,6);
                Files.delete(testFile(6));
                @DATA@.put("absent",!Files.exists(testFile(6)));
            } else if (mode.startsWith("cancel")) {
                int number = mode.equals("cancelEscape") ? 1 : mode.equals("cancelClose") ? 2 : 3;
                wire.delay(testFile(number));
                edit.@SET@("stop-"+number+" ");
                drop(mc,number);
            } else if ("newUpload".equals(mode)) {
                edit.@SET@("ok ");
                drop(mc,4);
            } else if ("attachment".equals(mode)) {
                edit.@SET@("multi-piece ");
                drop(mc,7);
            } else if ("control".equals(mode) || "path".equals(mode) || "opaque".equals(mode)) {
                @PREVIEW_ON@
                String value = "preview-"+tag;
                if (mode.equals("path"))
                    value = io.github.kituin.ChatImageCode.ImageAccess.fileUri(testFile(1));
                if (mode.equals("opaque")) {
                    drop(mc,1);
                    value = edit.@GET@();
                    edit.@SET@("");
                }
                if (mode.equals("control")) { @TYPE@ }
                else edit.@SET@(value);
                @DATA@.put("entered",edit.@GET@().equals(value));
                @DATA@.put("chars",value.length());
            } else throw new IllegalArgumentException(mode);
            if (!mode.equals("path")) @DATA@.put("input",edit.@GET@());
            @PHASE@=91; @AGE@=0;
            return;
        }
        if (@PHASE@ == 91 && @AGE@ >= 8) {
            if (!mode.equals("path") && @AGE@ == 8) snap(mc, @SEQ@+"-before");
            if ("text".equals(mode)) {
                @OPEN@(new @TITLE@());
                paste(mc,"outside",java.awt.datatransfer.DataFlavor.imageFlavor,
                      javax.imageio.ImageIO.read(testFile(1).toFile()),"outside-"+tag,false);
                @OPEN@(null);
            } else if ("cursor".equals(mode) || "selection".equals(mode)) @OPEN@(null);
            else if (mode.equals("control") || mode.equals("path") || mode.equals("opaque")) {
                if (@AGE@ < 50) return;
                @OPEN@(null);
            } else {
                submitted = ((@EDIT@)chat.getFocused()).@GET@();
                SoloWire.event("SUBMIT","mode",mode);
                @ENTER@
            }
            @PHASE@=92; @AGE@=0;
            return;
        }
        if (@PHASE@ == 92 && @AGE@ >= 12) {
            if (mode.startsWith("cancel")) {
                if (!wire.waiting()) return;
                @EDIT@ edit=(@EDIT@)chat.getFocused();
                if (!submitted.equals(edit.@GET@())) throw new IllegalStateException("Original draft lost");
                if (mode.equals("cancelEscape")) {
                    @ESC@
                    if (@SCREEN@ != chat) throw new IllegalStateException("Escape closed draft");
                    edit.@INSERT@("!");
                    @DATA@.put("edited",edit.@GET@());
                    SoloWire.event("ESCAPE");
                    wire.deliver();
                } else {
                    @OPEN@(null);
                    SoloWire.event("CLOSE");
                    if (mode.equals("cancelClose")) wire.deliver();
                }
                @PHASE@=93; @AGE@=0;
                return;
            }
            if (mode.equals("pair")) {
                if (!wire.waiting() || wire.stores<priorStores+2) return;
                @EDIT@ edit=(@EDIT@)chat.getFocused();
                if (!edit.@GET@().equals(submitted)) throw new IllegalStateException("Pending draft changed");
                edit.@INSERT@("!");
                @DATA@.put("pending",edit.@GET@());
                wire.deliver();
                @PHASE@=93; @AGE@=0;
                return;
            }
            if (mode.equals("failed") && @AGE@<45) return;
            @PHASE@=93; @AGE@=0;
            return;
        }
        if (@PHASE@ == 93 && @AGE@ >= 12) {
            boolean sent = mode.equals("pair") || mode.equals("files") || mode.equals("bitmap")
                    || mode.equals("draft") || mode.equals("attachment") || mode.equals("newUpload");
            if (sent && wire.sends==beforeSend) return;
            if (wire.sends != beforeSend+(sent?1:0)) throw new IllegalStateException("Unexpected send count");
            if (mode.startsWith("cancel")) {
                @DATA@.put("closed",@SCREEN@ == null);
                @DATA@.put("held",wire.waiting());
            }
            if ("failed".equals(mode) || "pair".equals(mode) || "cancelEscape".equals(mode)) {
                if (@SCREEN@ != chat) throw new IllegalStateException("Editable input was closed");
                @DATA@.put("after",((@EDIT@)chat.getFocused()).@GET@());
            }
            if (sent) @DATA@.put("sent",wire.lastSend);
            if (wire.lastRef!=null && mode.equals("attachment")) @DATA@.put("ref",wire.lastRef);
            snap(mc,@SEQ@+"-after");
            SoloWire.event("END","mode",mode);
            @DONE@(mc);
        }
    }

