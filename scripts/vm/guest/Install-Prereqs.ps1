# Runs inside the VM, elevated (non-interactive vmrun programs are not subject to UAC): installs WinFsp from the copy the host sent.
$p = Start-Process msiexec.exe -ArgumentList '/i', 'C:\CloudVaultTest\winfsp.msi', '/qn', 'ADDLOCAL=F.Main,F.User', '/l*v', 'C:\CloudVaultTest\winfsp-install.log' -Wait -PassThru
"exit=$($p.ExitCode)" | Out-File C:\CloudVaultTest\prereq.txt
