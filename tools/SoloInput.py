"""Build the test-only input source substitutions and an integrated connection observer."""
from pathlib import Path
import re
import textwrap

ROOT = Path(__file__).resolve().parent / "observers/extra"


def preview_fixture(inc, fabric):
    # In 1.19 only, vanilla ignores all edits without preview-capable server metadata.
    # Use this client-side fixture only for the integrated server, after opening chat.
    # The normal chat field and vanilla preview requester still have to produce the packet.
    if fabric:
        cls = "net.minecraft.client.network.ServerInfo"
        get, set_entry = "mc.getCurrentServerEntry()", "mc.setCurrentServerEntry"
        local = "mc.isInSingleplayer() && mc.getServer() != null"
        enabled = "mc.options.getChatPreview().getValue() && fixture.shouldPreviewChat()"
    else:
        cls = "net.minecraft.client.multiplayer.ServerData"
        get, set_entry = "mc.getCurrentServer()", "mc.setCurrentServer"
        local = "mc.isLocalServer() && mc.getSingleplayerServer() != null"
        enabled = "mc.options.chatPreview().get() && fixture.previewsChat()"
    start = "                @PREVIEW_ON@"
    end = '                @DATA@.put("chars",value.length());'
    if inc.count(start) != 1 or inc.count(end) != 1:
        raise ValueError("Unexpected preview input block")
    left,body = inc.split(start)
    body,right = body.split(end)
    edits = textwrap.indent(body + end, "    ")
    return left + f"""                if (!({local}) || {get} != null)
                    throw new IllegalStateException("Preview fixture requires an isolated integrated server");
                {cls} fixture = new {cls}("Integrated preview fixture", "127.0.0.1", false);
                fixture.setPreviewsChat(true);
                {set_entry}(fixture);
                try {{
                    if (!({enabled}) || {get} != fixture)
                        throw new IllegalStateException("Preview metadata inactive");
                    @DATA@.put("previewFixture", "integrated-server-info");{edits}
                }} finally {{
                    {set_entry}(null);
                }}
                if ({get} != null) throw new IllegalStateException("Preview fixture left installed");""" + right

def attach(key, source, inc, tokens):
    n=int(key[1:])
    fab,old,modern = n<=25,n==31,26<=n<=30 or n>=56
    clipboard = ("net.minecraft.client.util.Clipboard" if fab else
                 "net.minecraft.client.ClipboardHelper" if old else "com.mojang.blaze3d.platform.ClipboardManager")
    clipmethod = ("method_15977" if fab else "func_216487_a" if old else
                  "m_83995_" if n<=42 and n>=31 else "getClipboard")
    dropmethod = "method_29616" if fab else "func_238228_a_" if old else "m_91539_" if 31<=n<=42 else "onDrop"
    window = "getHandle" if fab else "handle" if modern else "getWindow"
    extra_count = 15<=n<=27 or 49<=n<=57
    params = "long.class, List.class"+(", int.class" if extra_count else "")
    args = f"mc.getWindow().{window}(), names" + (", 0" if extra_count else "")
    if n in (29,30):
        params,args="List.class","names"
    edit = "TextFieldWidget" if fab else "net.minecraft.client.gui.widget.TextFieldWidget" if old else "net.minecraft.client.gui.components.EditBox"
    extra_repeat = ",false" if n in (29,30) else ""
    def press(key):
        code = {"TAB": 258, "RETURN": 257, "ESCAPE": 256}[key]
        if n in (24,25): return f"chat.keyPressed(new net.minecraft.client.input.KeyInput({code},0,0));"
        if modern:
            return ("chat.keyPressed(new net.minecraft.client.input.KeyEvent("
                    f"com.mojang.blaze3d.platform.InputConstants.KEY_{key},0,0{extra_repeat}));")
        return f"chat.keyPressed({code},0,0);"
    def typed():
        if n in (24,25): return "new net.minecraft.client.input.CharInput(ch,0)"
        if modern: return "new net.minecraft.client.input.CharacterEvent(ch)"
        return "ch,0"
    supplier = "mc.getNetworkHandler().getCommandSource()" if fab else "mc.getConnection().getSuggestionsProvider()"
    preview = ""
    before = ""
    if n in (3,4,5):
        preview = 'if (msg instanceof net.minecraft.network.packet.c2s.play.RequestChatPreviewC2SPacket) observe("PREVIEW",msg);'
        before = "mc.options.getChatPreview().setValue("+("true" if n==3 else "net.minecraft.client.option.ChatPreviewMode.LIVE")+");"
    if n in (35,37):
        preview = 'if (msg instanceof net.minecraft.network.protocol.game.ServerboundChatPreviewPacket) observe("PREVIEW",msg);'
        before = "mc.options.chatPreview().set("+("true" if n==35 else "net.minecraft.client.multiplayer.chat.ChatPreviewStatus.LIVE")+");"
    if before:
        inc = inc.replace('            beforeSend = wire.sends;', '            if (mode.equals("control") || mode.equals("path") || mode.equals("opaque")) { '+before+' }\n            beforeSend = wire.sends;')
        before = ""
    if n in (3,35):
        inc = preview_fixture(inc, fab)
    command = ""
    if fab:
        prefix = "net.minecraft.network.packet."
        suffix = "common." if n>=10 else "play."
        out = prefix+"c2s."+suffix+"CustomPayloadC2SPacket"
        incoming = prefix+"s2c."+suffix+"CustomPayloadS2CPacket"
        send,suggest = prefix+"c2s.play.ChatMessageC2SPacket",prefix+"c2s.play.RequestCommandCompletionsC2SPacket"
        if n>=3:
            command='if(msg instanceof net.minecraft.network.packet.c2s.play.CommandExecutionC2SPacket) observe("COMMAND",msg);'
    elif old:
        out = "net.minecraft.network.play.client.CCustomPayloadPacket"
        incoming = "net.minecraft.network.play.server.SCustomPayloadPlayPacket"
        send,suggest = "net.minecraft.network.play.client.CChatMessagePacket","net.minecraft.network.play.client.CTabCompletePacket"
    else:
        prefix = "net.minecraft.network.protocol."+("common." if n>=42 or modern else "game.")
        out,incoming = prefix+"ServerboundCustomPayloadPacket",prefix+"ClientboundCustomPayloadPacket"
        send,suggest="net.minecraft.network.protocol.game.ServerboundChatPacket","net.minecraft.network.protocol.game.ServerboundCommandSuggestionPacket"
        if n>=35 or modern:
            command='if(msg instanceof net.minecraft.network.protocol.game.ServerboundChatCommandPacket) observe("COMMAND",msg);'
    receiver = capture = ""
    handle = """event("DELIVER","id",heldId);

        try {
            for(java.lang.reflect.Method candidate:original.getClass().getDeclaredMethods()){
                if(candidate.isBridge() || candidate.isSynthetic() || Modifier.isStatic(candidate.getModifiers())
                        || candidate.getReturnType()!=void.class || candidate.getParameterCount()!=1
                        || !candidate.getParameterTypes()[0].isInstance(listener)) continue;
                candidate.setAccessible(true);
                candidate.invoke(original,listener);
                return;
            }
            throw new IllegalStateException("Missing delayed packet handler");
        } catch (ReflectiveOperationException e) {throw new IllegalStateException(e);}
    """
    if 1 <= n <= 6 or n in (35, 37, 38):
        # These Fabric API and Forge releases skip their payload hooks on the Minecraft thread.
        # Keep the original connection's executor and listener even across a rejoin.
        receiver = "    private volatile io.netty.util.concurrent.EventExecutor receiver;\n"
        capture = "receiver=ctx.executor(); "
        invoke = (".apply((net.minecraft.network.listener.ClientPlayPacketListener)listener);"
                  if fab else ".handle((net.minecraft.network.protocol.game.ClientGamePacketListener)listener);")
        handle = """
        if (receiver == null || receiver.inEventLoop()) throw new IllegalStateException("Missing network thread");
        String id=heldId;
        io.netty.util.concurrent.Future<?> delivery=receiver.submit(() -> {
            event("DELIVER","id",id);
            ((%s)original)
                    %s
        });
        if (!delivery.awaitUninterruptibly(2,java.util.concurrent.TimeUnit.SECONDS) || !delivery.isSuccess())
            throw new IllegalStateException("Deferred STORED delivery failed",delivery.cause());
        """ % (incoming, invoke)
    tokens.update(RECEIVER=receiver, CAPTURE=capture)
    tokens.update(CLIPBOARD=clipboard,CLIPMETHOD=clipmethod,MOUSE="mouse" if fab else "mouseHandler",
                  DROP=dropmethod,DROPARGS=params,DROPVALUES=args,
                  DROPNAME="path.toString()" if n in (28,29,30,58) else "path",
                  KEYBOARD="keyboard" if fab else "keyboardHandler",EDIT=edit,
                  GET="getText" if fab else "getValue",SET="setText" if fab else "setValue",
                  CURSOR="setSelectionStart" if fab else "setCursorPosition",ANCHOR="setSelectionEnd" if fab else "setHighlightPos",
                  POS="getCursor" if fab else "getCursorPosition",SELECTION="getSelectedText" if fab else "getHighlighted",
                  INSERT="write" if fab else "insertText",TAB=press("TAB"),ENTER=press("RETURN"),ESC=press("ESCAPE"),
                  PROVIDER=supplier,TITLE="MainMenuScreen" if old else "TitleScreen",
                  TYPE="for(char ch:value.toCharArray()) chat.charTyped("+typed()+");",
                  PREVIEW_ON=before,OUT=out,IN=incoming,SEND=send,SUGGEST=suggest,HANDLE=handle,
                  PREVIEW=preview,COMMAND=command)
    if fab or modern:
        install = 'channel.pipeline().addBefore("packet_handler"'
        listener = "mc.getNetworkHandler()" if fab else "mc.getConnection()"
        replacement = f'channel.pipeline().addBefore("packet_handler","ci_wire",new SoloWire({listener}));\n            '
    else:
        install = 'gameChannel(mc.getConnection().getConnection()).pipeline().addBefore("packet_handler"'
        replacement = 'gameChannel(mc.getConnection().getConnection()).pipeline().addBefore("packet_handler","ci_wire",new SoloWire(mc.getConnection()));\n        '
    if source.count(install)!=1: raise ValueError("Unexpected integrated client connection")
    source=source.replace(install,replacement+install)
    hook = 'if ("flags".equals(op)) {'
    inc=inc.replace(hook,'if ("edit".equals(op)) {editStep(mc,cmd.get("mode").getAsString()); return true;}\n        '+hook)
    return source,inc


def additional(tokens):
    code = {}
    for file in ("InputSources","SoloClipboard","SoloWire"):
        body = (ROOT/(file+".java.in")).read_text(encoding="utf8")
        for key,value in tokens.items(): body=body.replace("@"+key+"@",value)
        if re.search(r"@[A-Z_]+@",body): raise ValueError("unresolved token "+file)
        code[file+".java"] = body
    return code
