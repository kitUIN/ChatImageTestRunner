import java.nio.file.Files;
import java.nio.file.Path;
import org.objectweb.asm.*;

/** Disable the title-screen fallback once Quick Play has already entered a world. */
public final class PatchStartup extends ClassVisitor {
    private static final String NETWORK = "chatimage/tests/ChatImageNetwork";
    private int edits;

    private PatchStartup(ClassWriter writer) {
        super(Opcodes.ASM9, writer);
    }

    @Override
    public MethodVisitor visitMethod(int access, String name, String desc, String signature, String[] exceptions) {
        var method = super.visitMethod(access, name, desc, signature, exceptions);
        if (!name.equals("acknowledge") || !desc.equals("()V")) return method;
        return new MethodVisitor(api, method) {
            @Override
            public void visitFieldInsn(int opcode, String owner, String field, String type) {
                super.visitFieldInsn(opcode, owner, field, type);
                if (opcode == Opcodes.PUTSTATIC && owner.equals(NETWORK)
                        && field.equals("command") && type.equals("I")) {
                    // TEXT is always acknowledged in-world before MOVE or any planned disconnection.
                    // Mark the initial connection complete even if the title fallback never ran.
                    edits++;
                    super.visitInsn(Opcodes.ICONST_1);
                    super.visitFieldInsn(Opcodes.PUTSTATIC, NETWORK, "firstConnect", "Z");
                }
            }
        };
    }

    public static void main(String[] args) throws Exception {
        var input = new ClassReader(Files.readAllBytes(Path.of(args[0])));
        var writer = new ClassWriter(input, 0);
        var patch = new PatchStartup(writer);
        input.accept(patch, 0);
        if (!input.getClassName().equals(NETWORK) || patch.edits != 1) {
            throw new IllegalStateException("Unexpected V44 observer startup logic");
        }
        Files.write(Path.of(args[1]), writer.toByteArray(), java.nio.file.StandardOpenOption.CREATE_NEW);
    }
}
