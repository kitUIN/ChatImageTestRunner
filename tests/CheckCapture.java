import java.nio.file.*;
import java.util.Arrays;
import chatimage.tests.CaptureBox;
import org.objectweb.asm.*;
import org.objectweb.asm.tree.*;
import org.objectweb.asm.tree.analysis.*;

public final class CheckCapture {
    private static void ok(boolean b) {if (!b) throw new AssertionError();}
    private static void mustFail(Runnable task) {
        try { task.run(); } catch (IllegalStateException wanted) {return;}
        throw new AssertionError("Expected a rejected observation");
    }
    public static void main(String[] args) throws Exception {
        mustFail(CaptureBox::left);
        CaptureBox.drawn(3,4,5,6);
        ok(CaptureBox.missing());
        CaptureBox.begin();
        CaptureBox.finish();
        ok(CaptureBox.missing());
        mustFail(CaptureBox::top);
        for (int[] box: new int[][]{{61,174,125,62},{61,143,125,93},{73,143,125,93},{6,8,44,22}}) {
            CaptureBox.begin();
            CaptureBox.drawn(box[0],box[1],box[2],box[3]);
            CaptureBox.finish();
            ok(!CaptureBox.missing() && Arrays.equals(box,new int[]{CaptureBox.left(),CaptureBox.top(),
                CaptureBox.width(box[2]),CaptureBox.height(box[3])}));
            mustFail(()->CaptureBox.width(16));
            mustFail(()->CaptureBox.height(24));
        }
        CaptureBox.begin();
        CaptureBox.drawn(3,4,14,10);
        mustFail(()->CaptureBox.drawn(3,4,14,10));
        CaptureBox.begin();
        mustFail(()->CaptureBox.drawn(-1,4,14,10));
        CaptureBox.begin();
        CaptureBox.finish();
        mustFail(CaptureBox::left);
        for (String arg:args) {
            ClassNode cn=new ClassNode();
            new ClassReader(Files.readAllBytes(Path.of(arg))).accept(cn,0);
            for(MethodNode m:cn.methods) {
                new Analyzer<BasicValue>(new BasicVerifier()).analyze(cn.name,m);
            }
            MethodNode draw=cn.methods.stream().filter(m->m.name.equals("method_25394")).findFirst().orElseThrow();
            int begin=0,end=0,mask=0,left=0,top=0,width=0,height=0;
            for (AbstractInsnNode n:draw.instructions) {
                if(!(n instanceof MethodInsnNode m)) continue;
                ok(!m.name.equals("method_47944"));
                if (!m.owner.equals("chatimage/tests/CaptureBox")) continue;
                switch (m.name) {
                    case "begin" -> begin++;
                    case "finish" -> end++;
                    case "missing" -> mask++;
                    case "left" -> left++;
                    case "top" -> top++;
                    case "width" -> width++;
                    case "height" -> height++;
                    default -> throw new AssertionError(m.name);
                }
            }
            ok(begin==1 && end==1 && mask==1 && left==1 && top==1 && width==1 && height==1);
        }
        System.out.println("Real draw geometry, stale, outside, duplicate, invalid, width and height controls passed. Verified render bytecode: "+args.length);
    }
}
