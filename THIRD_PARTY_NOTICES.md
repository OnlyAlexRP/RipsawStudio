# Third-party notices

Ripsaw Studio ships the components below next to its own executable. Each keeps its own licence; the Apache License 2.0 in `LICENSE` covers only the code of this repository.

## Under the MIT licence

* **NAudio** (`NAudio*.dll`), © Mark Heath and contributors.
* **Vortice.Windows** (`Vortice*.dll`), © Amer Koleci and contributors.
* **SharpGen.Runtime** (`SharpGen.Runtime*.dll`), © 2010-2017 Alexandre Mutel, 2017-2023 Jeremy Koritzinsky, 2023-2024 Amer Koleci.
* **AMD FidelityFX SDK 1.1.4**, used for FSR 3.1 frame generation (`FrameGen\amd_fidelityfx_dx12.dll`), © Advanced Micro Devices, Inc. The licence as AMD ships it is in `FrameGen\amd_fidelityfx_LICENSE.txt`.

All four are distributed under the MIT licence, whose terms are:

```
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

## Under their vendors' own terms

* **NVIDIA Video Effects runtime**, used for NVIDIA video frame generation (`FrameGen\VFG\NVVideoEffects.dll`, `NVCVImage.dll`, `nvVFXVideoFrameGeneration.dll`, `cudart64_12.dll`), © NVIDIA Corporation. The agreements as NVIDIA ships them are in `FrameGen\VFG\licenses`, and they govern any redistribution of those files, including a fork of this project.
* **Windows SDK .NET projection** (`Microsoft.Windows.SDK.NET.dll`, `WinRT.Runtime.dll`), © Microsoft Corporation, under the Windows SDK licence terms.

The .NET 8 Desktop Runtime is not shipped: the download build asks you to install Microsoft's own, and the Microsoft Store build gets it from the Store.
