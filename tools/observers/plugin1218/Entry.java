package chatimage.tests;
import net.fabricmc.loader.api.FabricLoader;
import net.fabricmc.api.ClientModInitializer;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.HexFormat;
import net.minecraft.SharedConstants;
public class Entry implements ClientModInitializer {
 public void onInitializeClient(){
  try {
   String run=System.getProperty("chatimage.test.run");
   Path out=Path.of(System.getenv("CHATIMAGE_EVIDENCE"));
   if(!out.getFileName().toString().equals(run)||!run.matches("[0-9]{8}-[0-9]{6}-[0-9a-f]{8}"))throw new IllegalStateException("missing run");
   var loader=FabricLoader.getInstance();
   var file=loader.getModContainer("chatimage").orElseThrow().getOrigin().getPaths().get(0);
   String hash=HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(Files.readAllBytes(file)));
   if(!hash.equals(System.getenv("CHATIMAGE_EXPECTED_SHA256")))throw new IllegalStateException("wrong jar");
   String version=loader.getModContainer("fabricloader").orElseThrow().getMetadata().getVersion().getFriendlyString();
   System.out.printf("CHATIMAGE_RELEASE %s %s %s %s %d%n",run,hash,SharedConstants.getCurrentVersion().name(),version,Runtime.version().feature());
   ChatImageWire.install();
  }catch(Exception e){throw new RuntimeException(e);}
 }
}
