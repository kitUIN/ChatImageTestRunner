import java.nio.file.*;
import java.util.*;
import org.objectweb.asm.*;
import org.objectweb.asm.tree.*;
import static org.objectweb.asm.Opcodes.*;

// Host-only build tool. Operates on two pinned test observer classes, never the game or the release.
public final class InstallCapture {
    static final String BOX="chatimage/tests/CaptureBox";
    static final String METHOD="method_25394";
    static final String DESC="(Lnet/minecraft/class_4587;IIF)V";
    static MethodInsnNode call(String name, String signature) {
        return new MethodInsnNode(INVOKESTATIC,BOX,name,signature,false);
    }
    static void require(boolean ok) {
        if (!ok) throw new IllegalStateException("Unknown or changed 1.19.3/4 observer shape");
    }
    static void assign(InsnList block, String owner, String field, String method) {
        block.add(new VarInsnNode(ALOAD,0));
        block.add(call(method,"()I"));
        block.add(new FieldInsnNode(PUTFIELD,owner,field,"I"));
    }
    public static void main(String[] args) throws Exception {
        ClassNode cn=new ClassNode();
        new ClassReader(Files.readAllBytes(Path.of(args[0]))).accept(cn,0);
        boolean solo=cn.name.equals("chatimage/tests/ChatProbe$Hover");
        require(solo || cn.name.equals("chatimage/tests/ChatImageNetwork$Probe"));
        MethodNode method=cn.methods.stream().filter(m->m.name.equals(METHOD) && m.desc.equals(DESC)).findFirst().orElseThrow();
        InsnList ins=method.instructions;
        String left=solo?"l":"left", top=solo?"t":"top";
        AbstractInsnNode begin=null, end=null, parent=null, visible=null;
        int widths=0,heights=0,positions=0,min=0,max=0;
        for(AbstractInsnNode n:ins.toArray()){
            if(n instanceof MethodInsnNode m){
                if(m.getOpcode()==INVOKESPECIAL && m.owner.equals("net/minecraft/class_408") &&
                        m.name.equals(METHOD) && m.desc.equals(DESC)){require(parent==null);parent=n;}
                if(m.owner.equals("net/minecraft/class_8000") && m.name.equals("method_47944")) positions++;
                if(begin!=null && end==null && m.owner.equals("java/lang/Math")){
                    if(m.name.equals("min")) min++;
                    if(m.name.equals("max")) max++;
                }
            }
            if(n instanceof FieldInsnNode f){
                if(f.getOpcode()==GETSTATIC && f.owner.equals("io/github/kituin/chatimage/client/ChatImageClient")
                        && f.name.equals("CONFIG")){require(begin==null);begin=n;}
                if(!f.owner.equals(cn.name))continue;
                if(f.getOpcode()==GETFIELD && f.name.equals("visible")){require(visible==null);visible=n;}
                if(f.getOpcode()!=PUTFIELD)continue;
                if(f.name.equals("w")){ins.insertBefore(n,call("width","(I)I"));widths++;}
                if(f.name.equals("h")){ins.insertBefore(n,call("height","(I)I"));heights++;}
                if(f.name.equals(top)){require(end==null);end=n;}
            }
        }
        require(parent!=null && visible!=null && begin!=null && end!=null && ins.indexOf(parent)<ins.indexOf(visible)
                && ins.indexOf(visible)<ins.indexOf(begin) && ins.indexOf(begin)<ins.indexOf(end) &&
                widths==1 && heights==1 && positions==1 && min==2 && max==2);
        // Keep all existing hit, message, readiness, texture, source and timing checks.
        // Every real frame refreshes the observer bounds, including all cropped GIF frames.
        ins.insertBefore(parent,call("begin","()V"));
        InsnList after=new InsnList();
        after.add(call("finish","()V"));
        after.add(new VarInsnNode(ALOAD,0));
        after.add(new InsnNode(ICONST_0));
        after.add(new FieldInsnNode(PUTFIELD,cn.name,"visible","Z"));
        ins.insert(parent,after);
        ins.insertBefore(visible,new InsnNode(POP));
        ins.set(visible,call("missing","()Z"));
        InsnList bounds=new InsnList();
        assign(bounds,cn.name,left,"left");
        assign(bounds,cn.name,top,"top");
        ins.insertBefore(begin,bounds);
        // Only remove the old, duplicated tooltip-position calculation. Debug locals
        // for that block are discarded instead of retaining references to deleted labels.
        method.localVariables=null;
        for(AbstractInsnNode i=begin;;){
            AbstractInsnNode next=i.getNext();
            require(!(i instanceof FrameNode || i instanceof JumpInsnNode));
            ins.remove(i);
            if(i==end)break;
            i=next;
        }
        ClassWriter writer=new ClassWriter(ClassWriter.COMPUTE_MAXS);
        cn.accept(writer);
        Files.write(Path.of(args[1]),writer.toByteArray(),StandardOpenOption.CREATE_NEW);
    }
}
