VOXELFORGE 1.5.53 - SOURCE MAP

Start here:
  Documentation/Architecture/PROJECT_STRUCTURE.md

Application startup:
  App/Startup

Main application UI:
  UI/Windows

Feature implementations:
  Features/<feature-name>

Shared systems:
  Core/<subsystem>
  Platform/<subsystem>

Diagnostics:
  Diagnostics/Performance
  Diagnostics/Resources

Documentation:
  Documentation/Guides
  Documentation/History
  Documentation/Architecture

Build:
  VoxelForge.Native.sln
  VoxelForge.Native.csproj
  Build-EXE.bat

MainWindow has been split across feature-specific partial class files. All partials
remain part of the same MainWindow type, so existing XAML event wiring and shared
state remain intact.

Diagnostics and benchmarking: Diagnostics/Performance/BenchmarkSuite.cs, Diagnostics/Performance/Diagnostics.cs. In-game controls are in the viewport top-right HUD; see Documentation/Guides/RESOURCE_DIAGNOSTICS_GUIDE.txt.
