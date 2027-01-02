# UILibrary

WPF controls and themes, GPL-3.0-or-later, see [LICENSE](LICENSE).

Version 0.4.0, the dlls are from the packages in https://github.com/fredfeldman/UILibrary/releases/tag/v0.4.0,
commit 9cae3a17b9bafbded33756b38269a4627ac7337c. The source of this version is on the same page.

UILibrary.Wpf.dll has one change on top of that version: panels can be docked in the center of `UiDockHost`
(`CenterTakesPanes`). It is built from commit 4e6ca85eae80439282739f3afd3c8022a374b4c9, branch `claude/dock-center`. A
newer version must have this change too, otherwise the waterfall cannot be a panel.

To use another version, replace the dlls and THIRD-PARTY-NOTICES.txt with those from its packages. Then update the
version here and in licenses/README.txt.
