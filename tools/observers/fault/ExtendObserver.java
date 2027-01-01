import org.objectweb.asm.*;
import org.objectweb.asm.tree.*;
import org.objectweb.asm.tree.analysis.*;
import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.zip.*;

/**
 * Extend the installed, version-specific test observer, never the release or game.
 * Use the observer's own mapped game calls for entry, input and rendering.
 */
public final class ExtendObserver implements Opcodes {
    private static final String NETWORK = "chatimage/tests/ChatImageNetwork";
    private static final String WIRE = "chatimage/tests/ChatImageWire";
    private static final String EXTENSION = "chatimage/tests/Recovery";
    private static final String CONTEXT = "Lio/netty/channel/ChannelHandlerContext;";
    private static void require(boolean ok, String detail) {
        if (!ok) throw new IllegalStateException(detail);
    }
    private static MethodInsnNode extension(String name, String desc) {
        return new MethodInsnNode(INVOKESTATIC, EXTENSION, name, desc, false);
    }
    private static AbstractInsnNode next(AbstractInsnNode n) {
        do n = n.getNext(); while (n.getOpcode() < 0);
        return n;
    }
    private static MethodNode byName(ClassNode c, String name) {
        var list = c.methods.stream().filter(m -> m.name.equals(name)).toList();
        require(list.size() == 1, c.name + " missing method " + name);
        return list.get(0);
    }
    private static void network(ClassNode c) {
        var count = byName(c, "frameCount");
        count.instructions.clear();
        count.instructions.add(extension("frameCount","()I"));
        count.instructions.add(new InsnNode(IRETURN));

        var tick = byName(c,"tick");
        int mc = -1, action = -1, step = -1, barrier = -1, hooked = 0;
        for (var n : tick.instructions.toArray()) {
            if (n instanceof MethodInsnNode call && call.desc.equals("()L" + call.owner + ";")
                    && call.owner.startsWith("net/minecraft/") && next(n) instanceof VarInsnNode store
                    && store.getOpcode() == ASTORE) mc = store.var;
            if (n instanceof MethodInsnNode call && call.name.equals("parseInt")) {
                step = barrier;
                barrier = ((VarInsnNode)next(n)).var;
            }
            if (n instanceof LdcInsnNode lit && (lit.cst.equals(90L) || lit.cst.equals(240L))) lit.cst = 480L;
            if (n instanceof LdcInsnNode lit && lit.cst.equals("STOP")) {
                action = ((VarInsnNode)next(n)).var;
                require(mc >= 0 && step > action && barrier > step, "Unexpected tick locals " + mc);
                var code = new InsnList();
                code.add(new VarInsnNode(ALOAD,mc));
                code.add(new VarInsnNode(ALOAD,action));
                code.add(new VarInsnNode(ILOAD,step));
                code.add(new VarInsnNode(ILOAD,barrier));
                code.add(extension("command","(Ljava/lang/Object;Ljava/lang/String;II)Z"));
                LabelNode normal = new LabelNode();
                code.add(new JumpInsnNode(IFEQ,normal));
                code.add(new InsnNode(RETURN));
                code.add(normal);
                tick.instructions.insertBefore(n, code);
                hooked++;
            }
        }
        require(hooked == 1,"Unknown tick driver");
        for (String name : List.of("tick","render")) {
            var m = byName(c,name);
            int changes = 0;
            for (var n : m.instructions.toArray()) {
                if (n instanceof FieldInsnNode f && f.owner.equals(WIRE) && f.name.equals("welcomed") && f.getOpcode() == GETSTATIC) {
                    m.instructions.insert(f,extension("ready","(Z)Z"));
                    changes++;
                }
            }
            require(changes > 0, "Missing welcome guard in " + name);
        }
        // Preserve each target's actual connect() signature, and the existing in-world readiness check.
        // This jar can only be used for R02-R07 and is never used for the held R01 upload.
        var rejoin = byName(c,"rejoin");
        boolean guard = false, login = false, ready = false;
        for (var n : rejoin.instructions.toArray()) {
            if (n instanceof LdcInsnNode lit && lit.cst.equals("Unexpected reconnect or late chat submission")) {
                rejoin.instructions.insertBefore(n,new InsnNode(POP));
                rejoin.instructions.insertBefore(n,new InsnNode(ICONST_1));
                guard = true;
            }
            if (n instanceof MethodInsnNode call && call.name.equals("resume") && call.owner.equals(WIRE)) {
                rejoin.instructions.set(n,extension("reconnect","(I)V"));
                login = true;
            }
            if (login && n instanceof IntInsnNode check && check.operand == 25) {
                var branch = next(n);
                require(branch.getOpcode() == IF_ICMPGE, "Unknown world-ready branch");
                var code = new InsnList();
                code.add(extension("reconnected","()V"));
                code.add(new InsnNode(RETURN));
                rejoin.instructions.insert(((JumpInsnNode)branch).label, code);
                ready = true;
            }
        }
        require(guard && login && ready,"Unsupported rejoin observer");
        // Expose the actual mapped screen creation prefix as an independent operation.
        var send = byName(c,"send");
        var screen = new MethodNode(ACC_STATIC,"newChat",send.desc.replace("Ljava/lang/String;",""),null,null);
        boolean complete = false;
        for (var n : send.instructions) {
            if (n.getOpcode() < 0) continue;
            require(!(n instanceof JumpInsnNode), "Unexpected screen constructor");
            screen.instructions.add(n.clone(new HashMap<>()));
            if (n instanceof MethodInsnNode call && call.getOpcode() == INVOKEVIRTUAL && call.desc.endsWith(")V")) {
                complete = true; break;
            }
        }
        require(complete, "No screen setter");
        screen.instructions.add(new InsnNode(RETURN));
        c.methods.add(screen);
    }
    private static void probe(ClassNode c) {
        var value = new MethodNode(0,"draftValue","()Ljava/lang/String;",null,null);
        boolean complete = false;
        for (var n : byName(c,"contains").instructions) {
            if (n.getOpcode() < 0) continue;
            value.instructions.add(n.clone(new HashMap<>()));
            if (n instanceof MethodInsnNode call && call.desc.equals("()Ljava/lang/String;")) {
                complete=true; break;
            }
        }
        require(complete, "No text field");
        value.instructions.add(new InsnNode(ARETURN));
        c.methods.add(value);
    }
    private static void wire(ClassNode c) {
        var send = byName(c,"write");
        int outgoing = 0;
        for (var n : send.instructions.toArray()) {
            if (n instanceof MethodInsnNode call && call.owner.equals(WIRE) && call.name.equals("frame")) {
                send.instructions.insertBefore(n,new InsnNode(DUP));
                send.instructions.insertBefore(n,extension("sent","(Ljava/lang/Object;)V"));
                outgoing++;
            }
        }
        require(outgoing == 1,"Unexpected write layout");
        var read = byName(c,"channelRead");
        int frames=0, forwards=0;
        for (var n : read.instructions.toArray()) {
            if (n instanceof MethodInsnNode call && call.owner.equals(WIRE) && call.name.equals("frame")) {
                // Consume (observer, decoded frame, ctx, packet). The existing finally block still releases
                // the decoder's private ByteBuf copy before a held packet can be forwarded.
                read.instructions.insertBefore(n,new VarInsnNode(ALOAD,1));
                read.instructions.insertBefore(n,new VarInsnNode(ALOAD,2));
                read.instructions.set(n,extension("receive","(Ljava/lang/Object;Ljava/lang/Object;" + CONTEXT + "Ljava/lang/Object;)V"));
                frames++;
            } else if (n instanceof MethodInsnNode call && call.getOpcode()==INVOKESPECIAL && call.name.equals("channelRead")) {
                read.instructions.set(n,extension("forward","(Ljava/lang/Object;" + CONTEXT + "Ljava/lang/Object;)V"));
                forwards++;
            }
        }
        require(frames == 1 && forwards == 1, "Unknown channelRead layout");
        byName(c,"channelInactive").instructions.insert(extension("offline","()V"));
        var events = byName(c,"eventAt");
        boolean changed = false;
        for (var n : events.instructions.toArray()) {
            if (n instanceof LdcInsnNode lit && lit.cst.equals("case_id")) {
                var insert = n.getNext();
                while (!(insert instanceof MethodInsnNode call && call.name.equals("put"))) insert = insert.getNext();
                events.instructions.insertBefore(insert,extension("caseId","(Ljava/lang/Object;)Ljava/lang/Object;"));
                changed = true;
            }
        }
        require(changed, "No wire case id");
    }
    private static byte[] edit(byte[] bytes, String expected) throws Exception {
        var c = new ClassNode();
        new ClassReader(bytes).accept(c, ClassReader.EXPAND_FRAMES);
        require(c.name.equals(expected), "Unexpected test class");
        switch (c.name) {
            case WIRE -> wire(c);
            case NETWORK -> network(c);
            case NETWORK+"$Probe" -> probe(c);
            default -> throw new IllegalStateException("Not a test class");
        }
        var out = new ClassWriter(ClassWriter.COMPUTE_FRAMES) {
            @Override protected String getCommonSuperClass(String a, String b) {
                if (a.equals(b)) return a;
                if (a.startsWith("java/") && b.startsWith("java/")) return super.getCommonSuperClass(a,b);
                return "java/lang/Object";
            }
        };
        c.accept(out);
        var result = out.toByteArray();
        var checked = new ClassNode();
        new ClassReader(result).accept(checked, ClassReader.EXPAND_FRAMES);
        for (var m : checked.methods) {
            new Analyzer<>(new BasicVerifier()).analyze(c.name,m);
        }
        return result;
    }
    public static void main(String... args) throws Exception {
        for (int i=1; i<args.length; i++) {
            var jar = Path.of(args[i]);
            var folder = Files.createDirectory(Path.of(args[0]).resolve(jar.getFileName()));
            try (var zip = new ZipFile(jar.toFile())) {
                for (String cls : List.of(NETWORK,WIRE,NETWORK+"$Probe")) {
                    String entry = cls+".class";
                    var edited = edit(zip.getInputStream(zip.getEntry(entry)).readAllBytes(),cls);
                    Files.write(folder.resolve(entry.substring(entry.lastIndexOf('/')+1)),edited,StandardOpenOption.CREATE_NEW);
                }
            } catch (Exception e) {
                throw new IllegalStateException(jar.getFileName().toString(),e);
            }
        }
    }
}
