# Third-Party Open-Source License Notices

LocalDrive integrates with and relies upon the following open-source software components. All original copyright notices, licenses, and redistribution terms are preserved below.

---

## 1. Rclone (Core Cloud Storage Engine)

- **Repository**: https://github.com/rclone/rclone
- **Website & Documentation**: https://rclone.org/
- **License**: MIT License
- **Integration Method**: External modular executable (`rclone.exe`) invoked via process argument lists and authenticated localhost Remote Control (`rc`) HTTP endpoints.

```text
Copyright (C) 2012 by Nick Craig-Wood http://www.craig-wood.com/nick/

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

---

## 2. WinFsp — Windows File System Proxy

- **Repository**: https://github.com/winfsp/winfsp
- **Website**: https://winfsp.dev/
- **License**: GPLv3 with the WinFsp FLOSS Special Exception
- **Integration Method**: Installed as a standalone, unmodified official Windows MSI package (`winfsp-*.msi`) from official GitHub Releases and consumed by `rclone mount` via WinFsp's standard FUSE/native interface. LocalDrive does not modify WinFsp source code or statically link WinFsp libraries; LocalDrive itself is licensed under the MIT License (an OSI-approved FLOSS license covered by the WinFsp FLOSS Exception).

```text
WinFsp - Windows File System Proxy
Copyright (C) Bill Zissimopoulos

This program is free software; you can redistribute it and/or modify
it under the terms of the GNU General Public License version 3 as
published by the Free Software Foundation.

SPECIAL EXCEPTION FOR FREE/LIBRE AND OPEN SOURCE SOFTWARE:

In addition, as a special exception, the copyright holder of WinFsp gives
you permission to combine WinFsp with Free/Libre and Open Source Software
(FLOSS) libraries, executables and other software components and to distribute
the resulting work alongside unmodified copies of WinFsp, provided that the
FLOSS component is distributed under an OSI-approved or FSF-approved license.

Full license text: https://github.com/winfsp/winfsp/blob/master/License.txt
```

---

## 3. .NET Runtime and NuGet Libraries

- **.NET Runtime / WPF (`Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`)** — Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (https://github.com/dotnet/runtime/blob/main/LICENSE.TXT, https://github.com/dotnet/wpf/blob/main/LICENSE.TXT).
- **`Microsoft.Data.Sqlite`** — Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License.
- **`Microsoft.Extensions.DependencyInjection`** — Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License.
- **`System.Security.Cryptography.ProtectedData`** — Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License.
- **`xUnit.net` (Test Suite only)** — Copyright (c) .NET Foundation and Contributors. Licensed under the Apache License, Version 2.0.
