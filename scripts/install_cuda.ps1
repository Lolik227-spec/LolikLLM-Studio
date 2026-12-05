$ErrorActionPreference = 'Continue'
$dir = 'E:\lolik LLM\tools'
$exe = Join-Path $dir 'cuda_13.5.0_windows_x86_64.exe'
$log = 'E:\lolik LLM\logs\cuda_install.log'
if (-not (Test-Path $exe)) {
    curl.exe -L --retry 10 --retry-delay 5 -o $exe 'https://developer.download.nvidia.com/compute/cuda/13.5.0/local_installers/cuda_13.5.0_windows_x86_64.exe' *> "$dir\cuda_dl.log"
}
"downloaded: $((Get-Item $exe).Length)" | Out-File $log -Append
& $exe -s nvcc_13.5 cudart_13.5 cublas_13.5 cublas_dev_13.5 nvrtc_13.5 *>> $log
"exit: $LASTEXITCODE" | Out-File $log -Append
