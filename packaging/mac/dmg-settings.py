# dmgbuild settings for the ChopUnpack installer disk image (a window with the app and a shortcut to Applications).
# Used by the release workflow:  dmgbuild -s dmg-settings.py -D app=... -D background=... -D icon=... "ChopUnpack" out.dmg
# `defines` is provided by dmgbuild.

app = defines.get("app", "stage/ChopUnpack.app")  # noqa: F821
appname = app.rstrip("/").split("/")[-1]

format = "UDZO"
filesystem = "HFS+"
files = [app]
symlinks = {"Applications": "/Applications"}

background = defines.get("background")  # noqa: F821
icon = defines.get("icon")  # noqa: F821  (the icon of the mounted disk)

window_rect = ((200, 120), (660, 400))
default_view = "icon-view"
icon_size = 128
text_size = 13
icon_locations = {appname: (160, 215), "Applications": (500, 215)}

show_status_bar = False
show_tab_view = False
show_toolbar = False
show_pathbar = False
show_sidebar = False
