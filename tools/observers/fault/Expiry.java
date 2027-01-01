package chatimage.expiry;

import java.lang.instrument.Instrumentation;
import java.lang.reflect.*;
import java.nio.file.*;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.ExecutorService;

/** Dedicated R06 observer. Lookup only, no class transformations, no clock or file manipulation. */
public final class Expiry {
    private static final Path ROOT=Paths.get("").toAbsolutePath().normalize();
    private static final Path REQUEST=ROOT.resolve("ci-expire.txt");
    private static void require(boolean valid, String why) {
        if (!valid) throw new IllegalStateException(why);
    }
    public static void premain(String run, Instrumentation classes) throws Exception {
        require(run.matches("[0-9]{8}-[0-9]{6}-[a-f0-9]{8}") && ROOT.getFileName().toString().equals("server") &&
            ROOT.getParent().getFileName().toString().equals(run) && ROOT.toRealPath().equals(ROOT) &&
            Files.readAllLines(ROOT.resolve("ci-expiry-enabled")).equals(Collections.singletonList(run)),
            "Expected an isolated R06 instance");
        Thread watch = new Thread(() -> {
            try {
                while (!Files.isRegularFile(REQUEST,LinkOption.NOFOLLOW_LINKS)) Thread.sleep(100);
                Class<?> protocol=null;
                for (Class<?> loaded : classes.getAllLoadedClasses()) {
                    if ("io.github.kituin.ChatImageCode.protocol.V2".equals(loaded.getName())) {
                        require(protocol==null,"Conflicting V2 instances");
                        protocol=loaded;
                    }
                }
                require(protocol!=null,"Missing production V2");
                final Class<?> v2=protocol;
                synchronized(v2) {
                    ExecutorService executor=(ExecutorService)get(v2,"worker");
                    executor.execute(() -> {
                        try { sweep(v2,run); } catch (Exception error) { fail(error); }
                    });
                }
            } catch (Exception error) { fail(error); }
        },"ChatImage-R06");
        watch.setDaemon(true);
        watch.start();
    }
    private static Object get(Object obj, String name) throws Exception {
        Class<?> type=obj instanceof Class?(Class<?>)obj:obj.getClass();
        Field f=type.getDeclaredField(name);
        f.setAccessible(true);
        return f.get(obj);
    }
    private static void fail(Exception error) {
        error.printStackTrace();
        try {
            Files.write(ROOT.resolve("ci-expire.error"),error.getClass().getSimpleName().getBytes(StandardCharsets.US_ASCII),
                StandardOpenOption.CREATE_NEW);
        } catch(Exception ignored) { }
    }
    private static String hash(Path file) throws Exception {
        StringBuilder out=new StringBuilder();
        for (byte b : MessageDigest.getInstance("SHA-256").digest(Files.readAllBytes(file)))
            out.append(String.format("%02x",b&255));
        return out.toString();
    }
    private static void sweep(Class<?> v2, String run) throws Exception {
        List<String> refs=Files.readAllLines(REQUEST);
        require(refs.size()==2 && !refs.get(0).equals(refs.get(1)) &&
            refs.stream().allMatch(s -> s.matches("ci://[0-9a-f]{32}\\.png")), "Wrong expiry references");
        Object store=get(v2,"server");
        Map<?,?> files=(Map<?,?>)get(store,"files");
        int ttl=(Integer)get(store,"TTL");
        require(files.size()==2 && ttl==86400, "Unexpected attachment count or TTL");
        Method now=v2.getDeclaredMethod("now");
        now.setAccessible(true);
        long before=(Long)now.invoke(null), after=Math.addExact(before,ttl*1000L+1);
        List<Path> paths=new ArrayList<>();
        StringBuilder data=new StringBuilder("{\"run\":\""+run+"\",\"ttl\":"+ttl+",\"before\":"+before+",\"after\":"+after+",\"entries\":[");
        for (String ref : refs) {
            Object entry=files.get(ref);
            Path file=(Path)get(entry,"file");
            long created=(Long)get(entry,"created");
            require(file.toRealPath().startsWith(ROOT) && ref.equals("ci://"+file.getFileName()) &&
                created<=before && before-created<ttl*1000L,"Expected a live isolated attachment");
            if (!paths.isEmpty()) data.append(",");
            paths.add(file);
            data.append("{\"ref\":\""+ref+"\",\"created\":"+created+",\"sha256\":\""+hash(file)+"\",\"absent\":true}");
        }
        Method sweep=store.getClass().getDeclaredMethod("sweep",long.class);
        sweep.setAccessible(true);
        sweep.invoke(store,after);
        for (String ref:refs) require(!files.containsKey(ref), "Expired attachment still indexed");
        for (Path file:paths) require(Files.notExists(file) &&
            Files.notExists(file.resolveSibling(".chatimage").resolve(file.getFileName()+".meta")), "Expired original retained");
        Path tmp=Files.write(ROOT.resolve("ci-expired.tmp"),data.append("]}").toString().getBytes(StandardCharsets.UTF_8),
            StandardOpenOption.CREATE_NEW);
        Files.move(tmp,ROOT.resolve("ci-expired.json"));
    }
}
