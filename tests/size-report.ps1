# Where does the native binary's size come from?
#
#   dotnet publish -c Release -r win-x64 -p:KnotNative=true -p:IlcGenerateMapFile=true
#   .\tests\size-report.ps1            # summary
#   .\tests\size-report.ps1 -Detail    # summary + what each bucket contains
#
# ILC's --map output (obj/.../native/*.map.xml) lists every node it emitted with its length.
# That is the only honest way to answer "what is inside these 2 MB": method code, type
# descriptors, frozen objects, embedded metadata and the dehydrated GC data the runtime needs.
# (The --mstat file is a binary blob with the symbol names concatenated in it - not usable
# per node.)
#
# The buckets are by *name prefix*, which is what the map gives us:
#   knot_*        our compiler (the assembly name is prefixed: knot_ or knot_lsp_)
#   S_P_CoreLib_* System.Private.CoreLib - the BCL: String, Dictionary, Number, Console, IO...
#   System_*      other BCL assemblies, per library (Json, RegularExpressions, ...)
#   __* / Internal* / Interop*  the NativeAOT runtime's own bookkeeping (see -Detail)
#   anything else type descriptors (EEType), statics and stubs of every type in the program

param([string]$Path, [switch]$Detail)

$ErrorActionPreference = 'Continue'

function Get-MapNodes([string]$file) {
    $nodes = @()
    foreach ($line in [System.IO.File]::ReadLines($file)) {
        if ($line -match '^\s*<([A-Za-z]+)\s+Name="([^"]*)"\s+Length="(\d+)"') {
            $nodes += [pscustomobject]@{ Kind = $Matches[1]; Name = $Matches[2]; Bytes = [int]$Matches[3] }
        }
    }
    return $nodes
}

function Get-Bucket([string]$name) {
    if ($name -like 'knot_*') { return 'our compiler code (method bodies)' }
    if ($name -like 'S_P_CoreLib_*') { return 'System.Private.CoreLib (BCL: String, Number, Dictionary, IO)' }
    if ($name -like 'System_Text_Json*') { return 'System.Text.Json' }
    if ($name -like 'System_Text_RegularExpressions*') { return 'System.Text.RegularExpressions' }
    if ($name -like 'System_*') { return 'other System.* libraries' }
    if ($name -like 'S_P_*') { return 'other System.Private.* libraries' }
    if ($name -like '__*' -or $name -like 'Interop*' -or $name -like 'Internal*') {
        return 'NativeAOT runtime bookkeeping (data tables, interop stubs)'
    }
    return 'type descriptors (EEType), statics, stubs'
}

# What the nodes of a bucket actually are, in plain words. Keyed by node kind.
$KindNotes = @{
    'MethodCode'                   = 'compiled machine code of one method'
    'GCInfo'                       = 'per-method GC stack maps (which slots hold references)'
    'DehydratedData'               = 'the compressed blob of GC/type/static data the runtime inflates on demand'
    'ArrayOfFrozenObjects'         = 'frozen objects: string literals, pre-built arrays and objects in read-only memory'
    'Metadata'                     = 'embedded reflection metadata (the little that survives trimming)'
    'ConstructedEEType'            = 'type descriptor: one per type, generic instantiation and array type'
    'TypeGenericDictionary'        = 'per-generic-type dictionary of static/GC pointers (List<int>, Dictionary<K,V>, ...)'
    'MethodGenericDictionary'      = 'per-generic-method dictionary of static/GC pointers'
    'WritableData'                 = 'one 8-byte slot per mutable static field (caches like EqualityComparer<T>.Default)'
    'MethodReadOnlyData'           = 'read-only per-method data (literal tables, switch tables)'
    'InterfaceDispatchCellSection'  = 'interface dispatch cells (each patched to the real target on first call)'
    'GenericTypesHashtable'        = 'runtime lookup table for generic type instantiations'
    'GenericMethodsHashtable'      = 'runtime lookup table for generic method instantiations'
    'ExternalReferencesTable'      = 'table of imported OS/runtime function pointers'
    'FieldRvaData'                 = 'read-only data behind static fields (lookup tables, frozen arrays)'
    'GCStatics'                    = 'GC-tracked static field storage of one type'
    'NonGCStatics'                 = 'non-GC static field storage of one type'
    'GCStaticsPreInitData'         = 'initial values for those static fields'
    'ReflectionVisibleGenericDefinitionEEType' = 'type descriptor for a generic definition reflection can see'
    'StaticsInfoHashtable'         = 'runtime lookup table for static bases'
}

$maps = @()
if ($Path) {
    $maps += (Get-Item $Path)
} else {
    $repo = Split-Path -Parent $PSScriptRoot
    $maps += Get-ChildItem -Path $repo -Recurse -Filter '*.map.xml' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notlike '*\obj\Debug\*' }
}
if ($maps.Count -eq 0) {
    Write-Host 'no .map.xml found: publish with -p:IlcGenerateMapFile=true first' -ForegroundColor Yellow
    exit 1
}

foreach ($map in $maps) {
    $nodes = Get-MapNodes $map.FullName
    $nodeKb = [math]::Round((($nodes | Measure-Object Bytes -Sum).Sum) / 1KB, 0)

    Write-Host ""
    Write-Host "=== $($map.BaseName -replace '\.map$','')  ($($nodes.Count) nodes, $nodeKb KB of node data) ===" -ForegroundColor Cyan

    $buckets = $nodes | Group-Object { Get-Bucket $_.Name } | ForEach-Object {
        [pscustomobject]@{
            Bucket = $_.Name
            KB = [math]::Round((($_.Group | Measure-Object Bytes -Sum).Sum) / 1KB, 0)
            Nodes = $_.Count
            Items = $_.Group
        }
    } | Sort-Object KB -Descending

    foreach ($bucket in $buckets) {
        Write-Host ("{0,7} KB  {1,5} nodes  {2}" -f $bucket.KB, $bucket.Nodes, $bucket.Bucket)
        if (-not $Detail) { continue }
        $bucket.Items | Group-Object Kind | ForEach-Object {
            [pscustomobject]@{
                Kind = $_.Name
                KB = [math]::Round((($_.Group | Measure-Object Bytes -Sum).Sum) / 1KB, 1)
                N = $_.Count
            }
        } | Sort-Object KB -Descending | Select-Object -First 6 | ForEach-Object {
            $note = if ($KindNotes.ContainsKey($_.Kind)) { $KindNotes[$_.Kind] } else { '' }
            Write-Host ("      {0,7} KB  {1,5} x  {2,-28} {3}" -f $_.KB, $_.N, $_.Kind, $note)
        }
        Write-Host ""
    }

    if ($Detail) {
        Write-Host "  biggest method bodies:" -ForegroundColor DarkGray
        $nodes | Where-Object { $_.Kind -eq 'MethodCode' } | Sort-Object Bytes -Descending | Select-Object -First 8 |
            ForEach-Object { Write-Host ("    {0,7} KB  {1}" -f [math]::Round($_.Bytes / 1KB, 1), $_.Name) }
        Write-Host ""
    }
}
Write-Host ""
