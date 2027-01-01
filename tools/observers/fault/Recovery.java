package chatimage.tests;

import io.netty.channel.ChannelHandlerContext;
import java.lang.reflect.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Lives in the independently packaged client test mod, never in ChatImage.
 * All user actions run inside its mapped tick callback. The play observer keeps
 * ownership of decoding, packet observation, chat HUD hit tests and screen capture.
 */
public final class Recovery {
    private static final String SUITE = System.getenv("CHATIMAGE_SUITE");
    private static final String ROLE = System.getenv("CHATIMAGE_ROLE").substring(8);
    private static final String RUN = System.getProperty("chatimage.test.run");
    private static final Path OUT = Paths.get(System.getenv("CHATIMAGE_EVIDENCE"));
    private static final Class<?> WIRE = load("chatimage.tests.ChatImageWire");
    private static final Class<?> NET = load("chatimage.tests.ChatImageNetwork");
    private static final Class<?> CACHE = load("io.github.kituin.ChatImageCode.ClientStorage");
    private static final boolean DUPLEX = "R02".equals(SUITE), RAW = "R03".equals(SUITE);
    private static final boolean EMPTY = "R04".equals(SUITE), RESTART = "R05".equals(SUITE);
    private static final boolean EXPIRY = "R06".equals(SUITE), DISK = "R07".equals(SUITE);
    private static final boolean B = "B".equals(ROLE);
    private static final String HTTP = System.getProperty("chatimage.test.http");
    private static volatile Runnable held;
    private static volatile boolean cut, acked, released;
    private static volatile Object paused;
    private static volatile int releaseBarrier;
    private static final String[] refs = new String[4];
    private static final Object[] frames = new Object[4], ids = new Object[4];
    private static String draft;
    private static int ticks;
    private static boolean issued, snapped;
    private static final Path HISTORY = Paths.get("ChatImageCache","history");
    static {
        require(SUITE.matches("R0[2-7]") && ("A".equals(ROLE) || B) &&
            RUN.matches("[0-9]{8}-[0-9]{6}-[a-f0-9]{8}") && RUN.equals(OUT.getFileName().toString()) &&
            System.getenv("CHATIMAGE_JOIN").matches("127\\.0\\.0\\.1:[1-9][0-9]{0,4}"), "Not an isolated recovery session");
    }
    private static void require(boolean valid, String why) {
        if (!valid) throw new IllegalStateException(why);
    }
    private static Class<?> load(String type) {
        try { return Class.forName(type, false, Recovery.class.getClassLoader()); }
        catch (ClassNotFoundException ex) { throw new IllegalStateException(type, ex); }
    }
    private static Class<?> type(Object obj) {
        return obj instanceof Class ? (Class<?>)obj : obj.getClass();
    }
    private static Field field(Object obj, String key) throws Exception {
        Field f=type(obj).getDeclaredField(key);
        f.setAccessible(true);
        return f;
    }
    private static Object get(Object obj, String key) throws Exception { return field(obj,key).get(obj); }
    private static void set(Object obj, String key, Object value) throws Exception { field(obj,key).set(obj,value); }
    private static Object call(Object obj, String name, Object... args) throws Exception {
        for (Method m : type(obj).getDeclaredMethods()) {
            if (!name.equals(m.getName()) || args.length != m.getParameterTypes().length) continue;
            m.setAccessible(true);
            try { return m.invoke(obj instanceof Class ? null : obj, args); }
            catch (InvocationTargetException ex) {
                if (ex.getCause() instanceof Exception) throw (Exception)ex.getCause();
                throw ex;
            }
        }
        throw new NoSuchMethodException(type(obj).getName()+"."+name);
    }
    private static void event(String kind, Object... pairs) {
        try { call(WIRE,"event",kind,pairs); }
        catch (Exception ex) { throw new IllegalStateException(kind,ex); }
    }
    private static String hash(Path path) throws Exception {
        StringBuilder hex = new StringBuilder();
        for (byte b : MessageDigest.getInstance("SHA-256").digest(Files.readAllBytes(path))) hex.append(String.format("%02x",b&255));
        return hex.toString();
    }
    private static int step() throws Exception { return (Integer)get(WIRE,"step"); }
    private static int generation() throws Exception { return (Integer)get(WIRE,"generation"); }
    public static Object caseId(Object original) { return "N01".equals(original) ? original : SUITE; }
    public static int frameCount() { return DUPLEX || RAW || RESTART ? 16 : 1; }
    public static boolean ready(boolean welcomed) {
        require(!EMPTY || !welcomed, "Unexpected WELCOME with an empty server");
        return EMPTY || welcomed;
    }
    public static void sent(Object f) throws Exception {
        if (RESTART && B && generation()==1 && step()==1 && (Integer)get(f,"type")==0x21 && (Integer)get(f,"next")==1)
            acked=true;
    }
    public static void receive(Object observer, Object f, final ChannelHandlerContext ctx, final Object packet) throws Exception {
        int kind = (Integer)get(f,"type");
        final String id = get(f,"id").toString().replace("-","");
        if (RESTART && B && generation()==1 && step()==1) {
            if (cut || (kind==0x20 && (Integer)get(f,"index")==1)) {
                paused=packet;
                if (!cut) {
                    cut = true;
                    event("DOWNLOAD_CUT","transfer_id",id,"index",1);
                }
                return;
            }
        }
        call(observer,"frame",f);
        if (DUPLEX && kind==0x11) {
            require(!released && held==null && paused==null,"Duplicate ACCEPT");
            paused=packet;
            held=() -> ctx.executor().execute(() -> {
                event("UNLOCKED","barrier",releaseBarrier,"transfer_id",id);
                ctx.fireChannelRead(packet);
                ctx.fireChannelReadComplete();
            });
            event("ACCEPT_HELD","transfer_id",id);
        }
    }
    public static void forward(Object observer, ChannelHandlerContext ctx, Object packet) {
        if (paused == packet) paused=null;
        else ctx.fireChannelRead(packet);
    }
    public static void offline() throws Exception {
        if (generation()==1 && step()==1 && (RESTART || RAW && B)) {
            event("OFFLINE");
            set(WIRE,"disconnected",true);
        }
    }
    public static void reconnect(int barrier) throws Exception {
        require((RESTART || RAW && B) && generation()==1 && step()==1 && barrier>0 &&
            (Boolean)get(WIRE,"disconnected") && !(Boolean)get(WIRE,"welcomed"),"No play disconnect");
        if (RAW) {
            require(!Boolean.getBoolean("chatimage.raw"), "Already in RAW mode");
            System.setProperty("chatimage.raw", "true");
            event("RAW_ONLY","barrier",barrier);
        }
        set(WIRE,"disconnected",false);
        set(WIRE,"resumeBarrier",barrier);
    }
    public static void reconnected() throws Exception {
        require(generation()==2 && (Boolean)get(WIRE,"welcomed"), "No second WELCOME");
        if (RESTART && B) {
            Object chat=get(NET,"chat");
            String ref=(String)get(WIRE,"receivedRef");
            require(cut && acked, "R05 interrupted download lacks a first DATA acknowledgement");
            require(ref!=null && ref.equals(get(chat,"ref")) && (Long)get(chat,"hit")!=0,
                "R05 lost interrupted hover identity");
            int samples=(Integer)get(chat,"samples");
            boolean visible=(Boolean)get(chat,"visible");
            require(!visible && samples==0 && !pending(chat), "R05 rendered a partial download");
            Set<?> before=(Set<?>)get(NET,"before"), history=(Set<?>)call(NET,"history");
            require(before.equals(history), "R05 history changed across restart");
            String error=discardedCache(ref);
            event("DISCARDED","ref",ref,"samples",samples,"disk_delta",history.size()-before.size(),
                "visible",visible,"entry",false,"in_flight",false,"error",error);
        }
        ack();
    }
    // ContainImage includes negative results. Never call getImage here, since that
    // method can start a disk restore and change the state we are observing.
    static String discardedCache(String ref) throws Exception {
        Object current=get(CACHE,"current");
        synchronized (current) {
            require(!(Boolean)get(current,"closed") && current==get(CACHE,"current"), "R05 stale cache instance");
            require(!((Map<?,?>)get(current,"entries")).containsKey(ref), "R05 retained an image or backed cache entry");
            require(!((Set<?>)get(current,"inFlight")).contains(ref), "R05 retained an in-flight request");
            Object error=((Map<?,?>)get(current,"errors")).get(ref);
            if (error==null) return "NONE";
            String code=((Enum<?>)call(error,"getError")).name();
            require(call(error,"getId")==null && ("NO_ATTACHMENT_CHANNEL".equals(code) ||
                "ATTACHMENT_UNAVAILABLE".equals(code)), "R05 unexpected cached result: "+code);
            return code;
        }
    }
    private static void ack() throws Exception {
        issued=false;
        snapped=false;
        ticks=0;
        call(NET,"acknowledge");
    }
    private static boolean pending(Object chat) throws Exception {
        try { return ((AtomicInteger)get(chat,"pending")).get()!=0; }
        catch (NoSuchFieldException sync) { return false; }
    }
    private static void block() throws Exception {
        Object cfg=get(CACHE,"settings");
        require("ChatImageCache".equals(get(cfg,"cachePath")) && (Integer)get(cfg,"maxMemoryMB")==0 &&
            (Integer)get(cfg,"maxDiskCacheMB")>0 && (Boolean)get(cfg,"diskCacheEnabled"), "Unisolated cache");
        set(cfg,"maxTextureMemoryMB",0);
        call(CACHE,"configure",cfg);
        Files.createDirectories(HISTORY.getParent());
        require(HISTORY.getParent().toRealPath().equals(HISTORY.getParent().toAbsolutePath().normalize()),"History parent link");
        if (Files.isDirectory(HISTORY, LinkOption.NOFOLLOW_LINKS)) Files.delete(HISTORY); // only a new empty directory
        Files.write(HISTORY,RUN.getBytes(StandardCharsets.US_ASCII),StandardOpenOption.CREATE_NEW);
        try {
            Files.createDirectories(HISTORY);
            throw new IllegalStateException("Disk fault not active");
        } catch (FileAlreadyExistsException expected) {
            event("WRITE_BLOCKED","memory",get(cfg,"maxMemoryMB"),"texture",get(cfg,"maxTextureMemoryMB"),
                "disk",get(cfg,"maxDiskCacheMB"),"marker",hash(HISTORY));
        }
    }
    // Inspect only. ClientStorage.getImage may start an asynchronous restore and would mask a bug.
    private static Object entryField(int index, String name) throws Exception {
        Object cache=get(CACHE,"current");
        synchronized (cache) {
            for (Map.Entry<?,?> e : ((Map<?,?>)get(cache,"entries")).entrySet())
                if (refs[index].equals(e.getKey())) return get(e.getValue(),name);
            return null;
        }
    }
    private static void cache(int index) throws Exception {
        if (DISK && index==1) {
            require(Files.isRegularFile(HISTORY,LinkOption.NOFOLLOW_LINKS) && entryField(1,"source")==null &&
                Arrays.equals(Files.readAllBytes(HISTORY),RUN.getBytes(StandardCharsets.US_ASCII)), "Disk marker changed");
            Path marker=Files.move(HISTORY,OUT.resolve("blocked.bin"));
            Files.createDirectory(HISTORY);
            event("WRITE_RESTORED","marker",hash(marker),"original",false);
            return;
        }
        require(entryField(index,"source")!=null,"No cached original");
        int expected=index==3?2:1, found=0;
        Path copy=Files.createDirectories(OUT.resolve("cache")).resolve(index+".bin");
        String previous=index==3 ? hash(copy.resolveSibling(DISK?"2.bin":"1.bin")) : "";
        try (DirectoryStream<Path> files=Files.newDirectoryStream(HISTORY)) {
            for (Path file : files) {
                require(Files.isRegularFile(file,LinkOption.NOFOLLOW_LINKS) && file.toString().endsWith(".bin"),"Unknown cache file");
                if (!hash(file).equals(previous)) Files.copy(file,copy);
                found++;
            }
        }
        require(found==expected && Files.isRegularFile(copy),"Incorrect cache population");
        event("CACHE","ref",refs[index],"sha256",hash(copy),"files",found);
    }
    private static Path snapshot(Object mc, Object chat, String name) throws Exception {
        if (!snapped) {
            set(chat,"frames",Files.createDirectories(OUT.resolve("notices")));
            call(chat,"capture",mc,name,System.nanoTime(),false);
            snapped=true;
        }
        Path path=OUT.resolve("notices").resolve(name+".png");
        return !pending(chat) && Files.isRegularFile(path) ? path : null;
    }
    private static void show(Object mc, String action, int index, int barrier) throws Exception {
        boolean open="OPEN".equals(action), expired="EXPIRED".equals(action);
        String ref=refs[index];
        if (!issued) {
            require(ref!=null,"Unknown reference");
            call(NET,"newChat",mc);
            Object chat=get(NET,"chat");
            event("PERMITTED","operation",action,"barrier",barrier,"ref",ref);
            call(chat,"start",ref,index);
            if (!open) set(chat,"frames",Files.createDirectories(OUT.resolve("frames").resolve(action+"-"+index)));
            issued=true;
            return;
        }
        Object chat=get(NET,"chat");
        if (expired) {
            if ((Long)get(chat,"hit")==0 || (Integer)get(chat,"ticks")<12) return;
            Object cache=get(CACHE,"current"), error;
            synchronized (cache) { error=((Map<?,?>)get(cache,"errors")).get(ref); }
            if (error==null || !"ATTACHMENT_UNAVAILABLE".equals(String.valueOf(call(error,"getError")))) return;
            require(call(error,"getId")==null && !(Boolean)get(chat,"visible"),"Expired texture rendered");
            Path shot=snapshot(mc,chat,"expired");
            if (shot==null) return;
            event("UNAVAILABLE","ref",ref,"sha256",hash(shot));
            ack();
            return;
        }
        if (!"COMPLETE".equals(String.valueOf(get(chat,"phase"))) || pending(chat)) return;
        Object frame=entryField(index,"frame");
        require(frame!=null,"Rendered frame disappeared");
        Object id=call(frame,"getId");
        require(id!=null,"Missing rendered texture");
        if (open) {
            if (DISK && index==3) {
                if (call(frames[2],"getId")!=null) return;
                require(call(frames[1],"getId")!=null && entryField(1,"source")==null &&
                    entryField(2,"source")!=null, "Lost only copy or disk record");
                event("EVICTED","ref",refs[2],"retained",refs[1]);
            }
            frames[index]=frame;
            ids[index]=id;
            cache(index);
        } else if ("HOT".equals(action)) {
            require(frame==frames[1] && id.equals(ids[1]),"Hot texture replaced");
        } else {
            require(frame!=frames[2] && !id.equals(ids[2]),"Stale texture on restore");
        }
        event("PREVIEW","ref",ref,"texture",id.toString());
        ack();
    }
    private static void local(Object mc) throws Exception {
        if (!issued) {
            call(NET,"newChat",mc);
            Object chat=get(NET,"chat");
            Path path=OUT.resolve("input/1.png");
            String uri=(String)call(load("io.github.kituin.ChatImageCode.ImageAccess"),"fileUri",path);
            Method insert=load("io.github.kituin.chatimage.paste.ChatDraft").getMethod("chatimage$insert",String.class);
            insert.invoke(chat,"[[CICode,url="+uri+"]]");
            draft=(String)call(chat,"draftValue");
            require(draft.startsWith("[[CICode,url=ci-draft://") && draft.endsWith("]]"),"Missing private token");
            event("LOCAL_SUBMIT","bytes",Files.size(path),"sha256",hash(path),"length",draft.length());
            call(chat,"submit",draft);
            issued=true;
            return;
        }
        if (++ticks<16) return;
        Object chat=get(NET,"chat");
        require(!(Boolean)get(WIRE,"welcomed") && draft.equals(call(chat,"draftValue")) && (Integer)get(chat,"ticks")>=12,
            "Lost draft or closed screen");
        Path shot=snapshot(mc,chat,"notice");
        if (shot==null) return;
        call(chat,"edit",draft+"!");
        event("LOCAL_REFUSED","length",((String)call(chat,"draftValue")).length(),"sha256",hash(shot));
        ack();
    }
    public static boolean command(Object mc, String action, int n, int barrier) throws Exception {
        if (action.equals("STOP") || action.equals("TEXT")) return false;
        require((Boolean)get(WIRE,"textSent") && (Boolean)get(WIRE,"textReceived") && n>=1 && n<=3,
            "No two-way chat before recovery");
        if (action.equals("REJOIN")) {
            require((RESTART || RAW && B) && n==1,"Unexpected rejoin");
            call(NET,"rejoin",mc,n,barrier);
        } else if (RAW && B && action.equals("RAW_LEAVE")) {
            call(WIRE,"step",n);
            event("RAW_LEAVE","barrier",barrier);
            call(NET,"leave",mc);
            set(NET,"left",false);
            ack();
        } else if (DUPLEX && action.equals("DUAL")) {
            call(NET,"upload",mc,n,barrier);
            event("DUPLEX_BEGIN","barrier",barrier,"file_name",((Path)get(NET,"input")).getFileName().toString());
            ack();
        } else if (DUPLEX && action.equals("UNLOCK")) {
            require(held!=null && !released && barrier>0,"Both ACCEPTs must be held");
            released=true;
            releaseBarrier=barrier;
            held.run();
            held=null;
            ack();
        } else if ((DUPLEX || RAW && B) && action.equals("ARM")) {
            require(step()==n,"Wrong recovery step");
            call(NET,"newChat",mc);
            ack();
        } else if (RESTART && B && n==1 && action.equals("CUT_DOWNLOAD")) {
            if (!(Boolean)get(NET,"submitted")) call(NET,"open",mc,n,barrier);
            else if (cut && acked) {
                Object chat=get(NET,"chat");
                require(!(Boolean)get(chat,"visible") && (Integer)get(chat,"samples")==0,"Partial download rendered");
                ack();
            }
        } else if (EMPTY || DISK || EXPIRY) {
            if (action.equals("ARM") && B && DISK && n==1 && !issued) {
                call(WIRE,"step",n);
                block();
                call(NET,"newChat",mc);
                ack();
                return true;
            }
            if (EMPTY && !B && action.equals("SEND")) {
                if (!issued) {
                    require(HTTP.matches("http://127\\.0\\.0\\.1:[1-9][0-9]{0,4}/[a-f0-9]{8}-chart\\.png"),"Expected loopback image");
                    call(WIRE,"step",n);
                    event("BEGIN","barrier",barrier);
                    call(NET,"send",mc,"[[CICode,url="+HTTP+",name=Probe-1]]");
                    issued=true;
                }
                if ((Boolean)get(WIRE,"chatSent")) ack();
            } else if (EMPTY && !B && action.equals("LOCAL")) local(mc);
            else if (B && action.equals("RECEIVE")) {
                refs[n]=EMPTY ? HTTP : (String)get(WIRE,"receivedRef");
                require(refs[n]!=null && !(Boolean)call(CACHE,"ContainImage",refs[n]),"Missing or warm image");
                event("COLD","ref",refs[n]);
                ack();
            } else if (B && Arrays.asList("OPEN","HOT","EXPIRED","RESTORE").contains(action)) {
                show(mc,action,"HOT".equals(action)?1:"RESTORE".equals(action)?2:n,barrier);
            } else return false;
        } else return false;
        return true;
    }
}
