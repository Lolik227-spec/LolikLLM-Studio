# Third-party notices

LolikLLM Studio bundles or links the following components. Their licenses and copyright
notices are reproduced or referenced here.

## llama.cpp / ggml (inference engine)

The `engine/` folder contains a compiled fork of
[llama.cpp](https://github.com/ggml-org/llama.cpp), including ggml and the CUDA backend.
Source: <https://github.com/ggml-org/llama.cpp> (MIT License).

```
MIT License

Copyright (c) 2023-2026 The ggml authors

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

Local modifications are released under the same MIT terms.

## .NET runtime and WPF

The self-contained application bundle contains the .NET runtime and Windows Desktop Framework,
distributed by Microsoft under the MIT License.
See <https://github.com/dotnet/runtime/blob/main/LICENSE.TXT>.

## Microsoft.Data.Sqlite / SQLitePCLRaw

`Microsoft.Data.Sqlite` is MIT licensed. `SQLitePCLRaw.bundle_e_sqlite3` is Apache-2.0 licensed.
SQLite itself is in the public domain.
See <https://www.sqlite.org/copyright.html> and
<https://github.com/ericsink/SQLitePCL.raw/blob/master/LICENSE.TXT>.

## Markdown rendering

The chat view uses an in-house Markdown renderer; no third-party Markdown package is bundled.

## Model weights

Model weights are **not** included in this repository or in the application bundle. They are
distributed by their publishers under their own terms:

- Ornith-1.5-9B: <https://huggingface.co/ornith-ai/Ornith-1.5-9B-GGUF>
- Ornith-1.5-9B DFlash: <https://huggingface.co/ornith-ai/Ornith-1.5-9B-DFlash>
- Ornith-1.5-35B-A3B: <https://huggingface.co/ornith-ai/Ornith-1.5-35B-A3B-GGUF>

## NVIDIA CUDA runtime

The engine bundle contains NVIDIA CUDA runtime redistributables (cudart, cuBLAS and related
libraries) obtained through the CUDA Toolkit. Their use is governed by the NVIDIA CUDA Toolkit
License Agreement: <https://docs.nvidia.com/cuda/eula/index.html>.
