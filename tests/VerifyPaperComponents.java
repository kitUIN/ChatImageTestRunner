package io.github.kituin.chatimage.message;

import com.google.gson.JsonParser;
import io.github.kituin.ChatImageCode.ChatImageConfig;
import java.nio.file.*;
import java.util.*;

public final class VerifyPaperComponents {
    public static void main(String... args) throws Exception {
        var row = new JsonParser().parse(Files.readAllLines(Path.of(args[0])).get(1)).getAsJsonObject();
        var body = new JsonParser().parse(row.get("tree").getAsString()).getAsJsonObject().getAsJsonArray("with").get(1).getAsJsonObject();
        var cfg = new ChatImageConfig();
        if (!cfg.experimentalTextComponentCompatibility) throw new AssertionError("join disabled");
        var cache = new ComponentScanner.Cache();
        cache.configure(cfg);
        var scanner = new ComponentScanner(cache,cfg.experimentalTextComponentCompatibility);
        List<ComponentScanner.Span> spans = new ArrayList<>();
        spans.add(scanner.append(body.get("text").getAsString()));
        for(var child:body.getAsJsonArray("extra")) spans.add(scanner.append(child.getAsJsonObject().get("text").getAsString()));
        scanner.boundary();
        if (spans.size()!=3 || !spans.stream().allMatch(s -> s.matches.size()==1)) throw new AssertionError("split match lost");
        var found=spans.get(0).matches.get(0);
        String ref=found.getDescriptor().getUrl();
        if (!ref.equals("ci://"+spans.get(1).text) || !row.get("text").getAsString().contains(ref) ||
                !spans.stream().allMatch(s -> s.matches.get(0)==found)) throw new AssertionError("wrong ref");
        System.out.println("Release ComponentScanner joined all three actual Paper segments into one complete matching reference.");
    }
}
