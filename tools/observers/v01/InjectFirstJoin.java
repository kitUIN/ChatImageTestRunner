import java.nio.file.*;
import java.util.zip.ZipFile;
import org.objectweb.asm.*;
import org.objectweb.asm.tree.*;
import org.objectweb.asm.tree.analysis.*;

/** Instruments just the Runner test class. Keeps its mapped rejoin, event, and capture code untouched. */
public final class InjectFirstJoin implements Opcodes {
    static final String DRIVER="chatimage/tests/ChatImageNetwork";
    public static void main(String[] args) throws Exception {
        var c=new ClassNode();
        try (ZipFile jar=new ZipFile(args[0])) {
            new ClassReader(jar.getInputStream(jar.getEntry(DRIVER+".class"))).accept(c,0);
        }
        if (!DRIVER.equals(c.name)) throw new IllegalStateException("not a Runner multiplayer observer");
        var tick=c.methods.stream().filter(x->x.name.equals("tick") && x.desc.equals("()V")).findFirst().orElseThrow();
        int hooks=0, client=-1;
        for (var n:tick.instructions.toArray()) {
            if (!(n instanceof MethodInsnNode call)) continue;
            if (call.owner.equals("net/minecraft/class_310") && call.name.equals("method_1551") &&
                    call.getNext() instanceof VarInsnNode s && s.getOpcode()==ASTORE) client=s.var;
            if (call.owner.equals("java/lang/System") && call.name.equals("nanoTime") && client>=0) {
                var ins=new InsnList();
                ins.add(new VarInsnNode(ALOAD,client));
                ins.add(new FieldInsnNode(GETSTATIC,DRIVER,"command","I"));
                ins.add(new FieldInsnNode(GETSTATIC,DRIVER,"left","Z"));
                ins.add(new MethodInsnNode(INVOKESTATIC,"chatimage/tests/FirstJoin","tick","(Lnet/minecraft/class_310;IZ)V",false));
                tick.instructions.insertBefore(n,ins);
                hooks++;
            }
        }
        if (hooks!=1) throw new IllegalStateException("unrecognized tick loop");
        ClassWriter writer=new ClassWriter(ClassWriter.COMPUTE_MAXS);
        c.accept(writer);
        byte[] raw=writer.toByteArray();
        var check=new ClassNode();
        new ClassReader(raw).accept(check,ClassReader.EXPAND_FRAMES);
        for (var method:check.methods) new Analyzer<>(new BasicVerifier()).analyze(check.name,method);
        Files.write(Path.of(args[1]),raw,StandardOpenOption.CREATE_NEW);
    }
}
