# Lan Mouse Improved pacman repository

This repository tracks the public `main` branch and publishes an x86_64 binary package from each successful GitHub Actions build. It is hosted in the `arch-repo` branch of [sdnisansala/lan-mouse-improved](https://github.com/sdnisansala/lan-mouse-improved).

## Add the repository

Append this section to `/etc/pacman.conf`:

```ini
[lan-mouse-improved]
SigLevel = Optional
Server = https://raw.githubusercontent.com/sdnisansala/lan-mouse-improved/arch-repo/lan-mouse-improved/os/$arch
```

Then refresh your package databases and install the fork:

```sh
sudo pacman -Syu lan-mouse-improved
```

The fork installs the same `lan-mouse` executable and desktop entry as the official package, so pacman will ask to remove the official `lan-mouse` package if it is installed.

The package also starts Lan Mouse automatically when you sign in to a graphical desktop session. It starts minimized to the system tray and keeps the input service running in the background. Click the tray icon or choose **Show Lan Mouse** to open the window; choose **Quit Lan Mouse** from the tray menu to stop it. Closing the window hides it to the tray.

Tray icons use the StatusNotifierItem protocol. KDE Plasma supports it directly; GNOME users need an AppIndicator/KStatusNotifierItem tray extension enabled. If a tray host is unavailable, Lan Mouse opens its window instead of starting invisibly.

## Package signatures

Packages are currently unsigned. The repository is served over HTTPS from GitHub, and `SigLevel = Optional` allows unsigned packages for this repository while still checking a signature if one is present. Use this repository only if you trust the project account and repository.

## Build locally

On Arch Linux, install the `base-devel` group and the package dependencies listed in `PKGBUILD`, then run:

```sh
makepkg -si
```
