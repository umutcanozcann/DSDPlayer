# Third-Party Notices

DSD Player is proprietary software of HopeTech (see LICENSE). It includes or uses the third-party components below, which remain under their own licenses.

## Microsoft .NET 9 — .NET Library License and MIT

- **What:** the .NET runtime and Windows Forms, version 9.0.23, included in the self-contained Windows build.
- **License:** Microsoft's [license information for .NET on Windows](https://github.com/dotnet/core/blob/main/license-information-windows.md) states that the .NET runtime included in a program published as a single file is licensed under the [.NET Library License](https://dotnet.microsoft.com/dotnet_library_license.htm), and that the other .NET files are licensed under the MIT License (text below).
- **Terms for users:** Use of the parts of .NET that are under the .NET Library License is subject to that license.
- **Source:** https://github.com/dotnet/runtime
- **Third-party notices of .NET:** `DOTNET-THIRD-PARTY-NOTICES.txt`

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## ASIO

ASIO is the audio driver interface developed by Steinberg Media Technologies GmbH. DSD Player contains no Steinberg SDK code; it talks to ASIO drivers that are already installed on the computer.
