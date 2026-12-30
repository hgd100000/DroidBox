import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.drawable.BitmapDrawable;
import android.graphics.drawable.Drawable;
import android.os.Looper;
import android.util.Base64;
import java.io.ByteArrayOutputStream;
import java.lang.reflect.Method;
import java.util.List;

public class DroidBoxHelper {
    public static void main(String[] args) {
        String mode = (args != null && args.length > 0) ? args[0] : "user";
        boolean wantSystem = "system".equalsIgnoreCase(mode);
        boolean wantAll = "all".equalsIgnoreCase(mode);
        boolean withIcons = args == null || args.length < 2 || !"noicon".equalsIgnoreCase(args[1]);

        try {
            if (Looper.getMainLooper() == null) {
                Looper.prepareMainLooper();
            }
            Class<?> atClass = Class.forName("android.app.ActivityThread");
            Method sysMain = atClass.getMethod("systemMain");
            Object at = sysMain.invoke(null);
            Method getSysCtx = atClass.getMethod("getSystemContext");
            Context ctx = (Context) getSysCtx.invoke(at);
            PackageManager pm = ctx.getPackageManager();

            List<ApplicationInfo> apps = pm.getInstalledApplications(PackageManager.MATCH_UNINSTALLED_PACKAGES);
            StringBuilder out = new StringBuilder();
            for (ApplicationInfo info : apps) {
                boolean isSys = (info.flags & ApplicationInfo.FLAG_SYSTEM) != 0;
                if (!wantAll && isSys != wantSystem) continue;

                String pkg = info.packageName;
                String label = "";
                try {
                    CharSequence cs = pm.getApplicationLabel(info);
                    if (cs != null) label = cs.toString();
                } catch (Throwable ignored) {}

                String iconB64 = "";
                if (withIcons) {
                    try {
                        Drawable d = pm.getApplicationIcon(info);
                        iconB64 = drawableToBase64(d, 40);
                    } catch (Throwable ignored) {}
                }

                out.setLength(0);
                out.append("{\"pkg\":\"").append(esc(pkg))
                   .append("\",\"label\":\"").append(esc(label))
                   .append("\",\"icon\":\"").append(iconB64)
                   .append("\"}");
                System.out.println(out.toString());
            }
            System.out.flush();
        } catch (Throwable t) {
            System.err.println("HELPER_ERR:" + t.getClass().getSimpleName() + ":" + t.getMessage());
            System.exit(1);
        }
    }

    private static String drawableToBase64(Drawable d, int size) {
        Bitmap bmp;
        if (d instanceof BitmapDrawable && ((BitmapDrawable) d).getBitmap() != null) {
            bmp = Bitmap.createScaledBitmap(((BitmapDrawable) d).getBitmap(), size, size, true);
        } else {
            bmp = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888);
            Canvas c = new Canvas(bmp);
            d.setBounds(0, 0, size, size);
            d.draw(c);
        }
        ByteArrayOutputStream bos = new ByteArrayOutputStream();
        bmp.compress(Bitmap.CompressFormat.PNG, 85, bos);
        return Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
    }

    private static String esc(String s) {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder(s.length() + 4);
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '\\': sb.append("\\\\"); break;
                case '"':  sb.append("\\\""); break;
                case '\n': sb.append("\\n"); break;
                case '\r': sb.append("\\r"); break;
                case '\t': sb.append("\\t"); break;
                default:
                    if (c >= 0x20) sb.append(c);
                    break;
            }
        }
        return sb.toString();
    }
}
