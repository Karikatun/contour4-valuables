param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Baseline,
    [string]$GameRoot = (Join-Path ${env:ProgramFiles(x86)} 'Steam/steamapps/common/REPO'),
    [string]$PackedAudit = (Join-Path $PSScriptRoot '../evidence/unity-packed-audit.json')
)

$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $GameRoot 'BepInEx/core/Mono.Cecil.dll')
$pluginName = 'Contour4Valuables.Contour4ValuablesPlugin'
$pluginEntry = 'plugins/Contour4Valuables/Contour4Valuables.dll'
$bundleEntry = 'plugins/Contour4Valuables/contour4-valuables.bundle'

function Read-Package([string]$Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Path).Path)
    try {
        $expected = @('manifest.json', 'README.md', 'icon.png', $pluginEntry, $bundleEntry)
        if (Compare-Object $expected @($zip.Entries.FullName) -CaseSensitive) {
            throw "Unexpected package entries in $Path"
        }
        $stream = $zip.GetEntry('manifest.json').Open()
        $reader = [IO.StreamReader]::new($stream)
        try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }

        $stream = $zip.GetEntry($bundleEntry).Open()
        try { $bundleHash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        $stream = $zip.GetEntry($pluginEntry).Open()
        $buffer = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($buffer)
            $buffer.Position = 0
            $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($buffer)
        } finally { $stream.Dispose() }

        $plugin = $assembly.MainModule.GetType($pluginName)
        $attribute = $plugin.CustomAttributes | Where-Object { $_.AttributeType.Name -ceq 'BepInPlugin' }
        if ($manifest.version_number -cne $assembly.Name.Version.ToString(3) -or
            $manifest.version_number -cne $attribute.ConstructorArguments[2].Value) {
            throw "Manifest, DLL and BepInPlugin versions diverge in $Path"
        }

        $rows = [ordered]@{}
        $init = $plugin.Methods | Where-Object Name -CEQ '.cctor'
        foreach ($instruction in $init.Body.Instructions) {
            if ($instruction.OpCode.Name -cne 'newobj' -or $instruction.Operand.DeclaringType.Name -cne 'Spec') { continue }
            $fields = @{}
            $current = $instruction.Previous
            foreach ($field in 'durability', 'fragility', 'volume', 'maximum', 'minimum', 'mass', 'vector', 'depth', 'height', 'width', 'folder', 'key') {
                $fields[$field] = if ($field -eq 'volume') { $current.ToString() -replace '^IL_\w+: ', '' } else { $current.Operand }
                $current = $current.Previous
            }
            if ($fields.vector.DeclaringType.FullName -cne 'UnityEngine.Vector3' -or $rows.Contains($fields.key)) {
                throw "Unexpected Spec initialization in $Path"
            }
            $fields.Remove('vector')
            $key = $fields.key
            $rows.Add($key, $fields)
        }
        if ($rows.Count -ne 20) { throw "Expected twenty packaged Specs in $Path" }
        return @{ manifest = $manifest; bundle = $bundleHash; assembly = $assembly; buffer = $buffer; specs = $rows; plugin = $plugin }
    } finally { $zip.Dispose() }
}

function Get-Protocol($Assembly) {
    foreach ($type in $Assembly.MainModule.Types | Where-Object Name -IN 'ValuableApi', 'StockLoot') {
        foreach ($entry in @($type) + @($type.NestedTypes)) {
            foreach ($method in $entry.Methods | Where-Object HasBody) {
                $method.FullName
                $method.Body.Instructions | ForEach-Object { $_.ToString() }
            }
        }
    }
}

function Assert-MassWrite($Instructions, [string]$Opcode, [string]$Operand) {
    $assignments = @($Instructions | Where-Object { $_.OpCode.Name -ceq $Opcode -and $_.Operand.FullName -clike $Operand })
    if ($assignments.Count -ne 1 -or $assignments[0].Previous.Operand.FullName -cnotlike '*Spec::Mass') {
        throw "Pack builder no longer writes Spec.Mass to $Operand"
    }
}

$before = Read-Package $Baseline
$after = Read-Package $Candidate
if ($before.bundle -cne $after.bundle) { throw 'AssetBundle bytes changed' }
if (((Get-Protocol $before.assembly) -join "`n") -cne ((Get-Protocol $after.assembly) -join "`n")) {
    throw 'Explicit API or stock placement protocol changed'
}
if (($before.manifest.dependencies -join '|') -cne ($after.manifest.dependencies -join '|')) {
    throw 'Package dependencies changed'
}
if (($before.specs.Keys -join '|') -cne ($after.specs.Keys -join '|')) { throw 'Spec keys or ordering changed' }

$audit = Get-Content -LiteralPath $PackedAudit -Raw | ConvertFrom-Json
if (!$audit.success -or $audit.items.Count -ne $after.specs.Count) { throw 'Packed Unity audit is missing or incomplete' }

$create = ($after.plugin.Methods | Where-Object Name -CEQ 'Create').Body.Instructions
Assert-MassWrite $create 'stfld' 'System.Single PhysAttribute::mass'
Assert-MassWrite $create 'callvirt' '*UnityEngine.Rigidbody::set_mass(System.Single)'
$original = @($create | Where-Object { $_.OpCode.Name -ceq 'ldsfld' -and $_.Operand.Name -ceq 'OriginalMass' })
if ($original.Count -ne 1 -or $original[0].Next.Next.Next.Next.Operand.FullName -cnotlike '*Spec::Mass' -or
    $original[0].Next.Next.Next.Next.Next.OpCode.Name -cne 'stind.r4') {
    throw 'Pack builder no longer initializes the native mass reset target'
}

foreach ($key in $after.specs.Keys) {
    $old = $before.specs[$key]
    $new = $after.specs[$key]
    foreach ($field in $old.Keys | Where-Object { $_ -ne 'mass' }) {
        if ($old[$field] -cne $new[$field]) { throw "Unexpected change to $key / $field" }
    }
    $unity = @($audit.items | Where-Object key -CEQ $key)
    if ($unity.Count -ne 1 -or !$unity[0].settled -or !$unity[0].contactFit -or
        [Math]::Abs($unity[0].mass - $new.mass) -gt 0.00001 -or $new.mass -le 0 -or $new.mass -ge $old.mass) {
        throw "Mass or packed audit mismatch in $key"
    }
    [pscustomobject]@{ key = $key; baseline = $old.mass; candidate = $new.mass }
}
