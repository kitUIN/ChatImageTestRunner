package chatimage.tests;
import net.minecraft.*;

public final class VerifyV01Join {
    private static void expect(boolean ok) { if (!ok) throw new AssertionError(); }
    private static void ticks(class_310 mc, int n) {
        for(int i=0;i<n;i++) FirstJoin.tick(mc,1,false);
    }
    public static void main(String... args) {
        class_310 mc=new class_310();
        mc.field_1755=new class_442();
        switch(args[0]) {
            case "title":
                mc.overlay=new class_4071(); ticks(mc,80);
                expect(mc.field_1755 instanceof class_442);
                mc.overlay=null;
                ticks(mc,11);
                expect(mc.field_1755 instanceof class_442);
                ticks(mc,1);
                expect(mc.field_1755 instanceof class_412 &&
                       ((class_412)mc.field_1755).target.equals(System.getenv("CHATIMAGE_JOIN")));
                mc.field_1755=new class_442();
                break;
            case "vanilla":
                mc.field_1755=new class_412(new class_442(),mc,new class_642("test","127.0.0.1:1",false));
                ticks(mc,1); mc.field_1755=new class_442(); break;
            case "online":
                mc.connection=new class_634(); ticks(mc,1); mc.connection=null; break;
            case "joined":
                mc.field_1687=new class_638(); ticks(mc,1); mc.field_1687=null; break;
            case "left":
                FirstJoin.tick(mc,1,true); break;
            case "recovery":
                FirstJoin.tick(mc,2,false); break;
            case "integrated":
                mc.integrated=true;
                // fall through
            case "invalid":
                try { ticks(mc,80); throw new AssertionError("bad session accepted"); }
                catch (IllegalStateException expected) { }
                break;
            default: throw new AssertionError();
        }
        ticks(mc,100);
        expect(mc.field_1755 instanceof class_442);
    }
}
