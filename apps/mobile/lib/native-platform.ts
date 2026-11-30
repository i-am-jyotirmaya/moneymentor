import { Capacitor } from "@capacitor/core";
import { Directory, Encoding, Filesystem } from "@capacitor/filesystem";
import { Share } from "@capacitor/share";
import {
  saveExport as saveBrowserExport,
} from "../../web/lib/platform";

export async function saveExport(blob: Blob, fileName: string) {
  if (!Capacitor.isNativePlatform()) return saveBrowserExport(blob, fileName);
  // Use private cache storage, not world-readable external storage.
  const path = `exports/${fileName.replace(/[^a-zA-Z0-9._-]/g, "_")}`;
  const { uri } = await Filesystem.writeFile({
    path, directory: Directory.Cache, encoding: Encoding.UTF8,
    data: await blob.text(), recursive: true,
  });
  // Keep the cached file available while the receiving app reads its FileProvider URI.
  // A later export replaces it; the OS may evict this private cache at any time.
  await Share.share({ title: "Spndrr data export", files: [uri] });
}

// The WebView is a single document: opening /privacy in a new window would replace the
// current screen, so shared links show the policy in an in-app sheet instead.
export function opensDocumentsInApp() {
  return Capacitor.isNativePlatform();
}
