param([Parameter(Mandatory)][string]$GameDir)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
[void][Reflection.Assembly]::LoadFrom((Join-Path $GameDir 'BepInEx/core/Mono.Cecil.dll'))
$assembly = Join-Path $GameDir 'SimplePlanes 2_Data/Managed/Game.dll'
$module = [Mono.Cecil.ModuleDefinition]::ReadModule($assembly)
$terms = [Collections.Generic.List[object]]::new()

function Add-GameTerm([string]$group, [string]$scope, $term) {
    if ($term -is [string] -and $term -match '[A-Za-z]') {
        $terms.Add(@($group, $scope, $term))
    }
}

try {
    foreach ($type in $module.GetTypes()) {
        $scope = "PartProperties_$($type.Name)"
        foreach ($attribute in $type.CustomAttributes) {
            if ($attribute.AttributeType.Name -eq 'PartModifierDesignerHeaderAttribute') {
                Add-GameTerm Header $scope $attribute.ConstructorArguments[0].Value
            }
        }
        foreach ($member in @($type.Fields) + @($type.Properties) + @($type.Methods)) {
            foreach ($attribute in $member.CustomAttributes) {
                $name = $attribute.AttributeType.Name
                if ($name -like 'DesignerProperty*') {
                    foreach ($property in $attribute.Properties) {
                        if ($property.Name -in 'Label', 'Tooltip', 'Description') {
                            Add-GameTerm $property.Name $scope $property.Argument.Value
                        }
                    }
                    if ($name -eq 'DesignerPropertyToggleButtonAttribute') {
                        foreach ($option in $attribute.ConstructorArguments[0].Value) {
                            Add-GameTerm Toggle $scope $option.Value
                        }
                    }
                }
                elseif ($attribute.ConstructorArguments.Count -gt 0) {
                    $value = $attribute.ConstructorArguments[0].Value
                    switch ($name) {
                        VariableOutputAttribute { Add-GameTerm Output VariableOutputsDialog $value }
                        DisplayNameAttribute { Add-GameTerm DisplayName SettingsDialog $value }
                        EnumOptionAttribute { Add-GameTerm Option SettingsDialog $value }
                        InputCategoryAttribute { Add-GameTerm Category ControlSettingsDialog $value }
                    }
                }
            }
        }
    }
    ConvertTo-Json -InputObject $terms -Compress -Depth 3
}
finally {
    $module.Dispose()
}
