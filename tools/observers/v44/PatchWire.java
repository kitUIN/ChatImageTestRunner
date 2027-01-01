import java.nio.file.Files;
import java.nio.file.Path;
import org.objectweb.asm.*;

/** Replace one payload copy in a locked V44 observer, retaining its variant-specific fault hooks. */
public final class PatchWire extends ClassVisitor {
    private static final String PAYLOAD = "net/minecraft/network/protocol/common/custom/CustomPacketPayload";
    private static final String BUFFER = "Lnet/minecraft/network/FriendlyByteBuf;";
    private static final String DECODE = "(L" + PAYLOAD + ";Z)Lio/github/kituin/ChatImageCode/protocol/Frame;";
    private int edits;

    private PatchWire(ClassWriter writer) {
        super(Opcodes.ASM9, writer);
    }

    @Override
    public MethodVisitor visitMethod(int access, String name, String desc, String signature, String[] exceptions) {
        var method = super.visitMethod(access, name, desc, signature, exceptions);
        if (!name.equals("decodePayload") || !desc.equals(DECODE)) return method;
        return new MethodVisitor(api, method) {
            @Override
            public void visitMethodInsn(int opcode, String owner, String name, String desc, boolean itf) {
                if (opcode == Opcodes.INVOKEINTERFACE && itf && owner.equals(PAYLOAD)
                        && name.equals("write") && desc.equals("(" + BUFFER + ")V")) {
                    edits++;
                    super.visitMethodInsn(Opcodes.INVOKESTATIC, "chatimage/tests/V44Payload", "copy",
                            "(L" + PAYLOAD + ";" + BUFFER + ")V", false);
                } else {
                    super.visitMethodInsn(opcode, owner, name, desc, itf);
                }
            }
        };
    }

    public static void main(String[] args) throws Exception {
        var input = new ClassReader(Files.readAllBytes(Path.of(args[0])));
        var writer = new ClassWriter(input, 0);
        var patch = new PatchWire(writer);
        input.accept(patch, 0);
        if (!input.getClassName().equals("chatimage/tests/ChatImageWire") || patch.edits != 1) {
            throw new IllegalStateException("Unexpected V44 observer payload reader");
        }
        Files.write(Path.of(args[1]), writer.toByteArray(), java.nio.file.StandardOpenOption.CREATE_NEW);
    }
}
