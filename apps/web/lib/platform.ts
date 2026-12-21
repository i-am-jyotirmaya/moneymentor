type PlatformServices = {
  saveExport: (blob: Blob, fileName: string) => Promise<void>;
  // Native shells can't open a second document without leaving the current screen.
  opensDocumentsInApp: () => boolean;
};
let platformServices: PlatformServices | undefined;

// Mobile installs its adapters at startup; the web build has no native dependencies.
export function configurePlatform(services: PlatformServices) {
  platformServices = services;
  return () => { if (platformServices === services) platformServices = undefined; };
}

export async function saveExport(blob: Blob, fileName: string) {
  if (platformServices) return platformServices.saveExport(blob, fileName);
  const url = URL.createObjectURL(blob);
  try {
    const anchor = document.createElement("a");
    anchor.href = url;
    anchor.download = fileName;
    anchor.click();
  } finally {
    URL.revokeObjectURL(url);
  }
}

// Browsers open documents such as the privacy policy in a new tab, so forms stay intact.
export function opensDocumentsInApp() {
  return platformServices?.opensDocumentsInApp() ?? false;
}
