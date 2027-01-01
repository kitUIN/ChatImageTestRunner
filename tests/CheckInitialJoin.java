package chatimage.tests;

import net.minecraft.*;
import java.util.concurrent.atomic.AtomicInteger;

public final class CheckInitialJoin {
    private static void check(boolean condition) { if (!condition) throw new AssertionError(); }
    private static void reject(Thread task,Object owner,String address,int port) {
        try {
            JoinBarrier.schedule(task,owner,address,port);
            throw new AssertionError("untrusted or duplicate connection accepted");
        } catch (IllegalStateException expected) { }
    }
    public static void main(String... args) throws Exception {
        var client=new class_310();
        var screen=new class_437();
        client.field_1755=screen;
        AtomicInteger n=new AtomicInteger();
        Thread task=new Thread(n::incrementAndGet);
        final int port=Integer.parseInt(args[0]);
        reject(task,screen,"127.0.0.1",port+1);
        reject(task,screen,"192.0.2.1",port);
        if ("already-loaded".equals(args[1])) JoinBarrier.complete();
        JoinBarrier.schedule(task,screen,"127.0.0.1",port);
        if (!"already-loaded".equals(args[1])) {
            reject(new Thread(),screen,"127.0.0.1",port);
            for (int i=0;i<800;i++) JoinBarrier.rendered(client);
            check(task.getState()==Thread.State.NEW && n.get()==0);
            client.overlay=new class_4071();
            JoinBarrier.complete();
            for (int i=0;i<90;i++) JoinBarrier.rendered(client);
            check(task.getState()==Thread.State.NEW && n.get()==0);
            client.overlay=null;
        }
        if ("cancel".equals(args[1])) {
            client.field_1755=new class_437();
            try { JoinBarrier.rendered(client); throw new AssertionError("stale screen accepted"); }
            catch (IllegalStateException expected) { }
            check(task.getState()==Thread.State.NEW);
            return;
        }
        for (int i=0;i<6;i++){ JoinBarrier.rendered(client); JoinBarrier.complete(); }
        task.join(2000);
        check(n.get()==1);
        Thread rejoin=new Thread(n::incrementAndGet);
        JoinBarrier.schedule(rejoin,new class_437(),"127.0.0.1",port);
        rejoin.join(2000);
        check(n.get()==2);
    }
}
