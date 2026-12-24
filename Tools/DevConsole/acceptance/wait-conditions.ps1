# Shared by invoke-acceptance.ps1 and its offline tests. Reads a Status answer, sends nothing.

function Test-WaitCondition($Status, [string] $Until, [long] $AfterTicket = 0) {
    $joined = [long]$Status.joinTicket -gt $AfterTicket
    switch ($Until) {
        'Title'          { [bool]$Status.title }
        'Disconnected'   { !$Status.playing -and !$Status.reconnecting -and $Status.state -in $null,'Idle','Failed' }
        'KeyPrompt'      { [bool]$Status.keyPrompt }
        'SpawnOrPlaying' { $joined -and ($Status.playing -or @($Status.spawnOptions).Count -gt 0) }
        'Playing'        { $joined -and [bool]$Status.playing }
        'Leading'        { $joined -and $Status.playing -and $Status.leading }
        'Following'      { $joined -and $Status.playing -and $Status.following }
        default          { throw "Unknown condition: $Until" }
    }
}

# No session and no retry. It is normal for a moment after Join, so the caller waits a little first.
function Test-WaitDropped($Status, [string] $Until) {
    $Until -in 'SpawnOrPlaying','Playing','Leading','Following' -and $Status.state -in $null,'Idle','Failed' -and
        !$Status.reconnecting -and !$Status.loading -and !$Status.playing
}

# A state in which waiting longer changes nothing, because the game waits for the player.
function Get-WaitProblem($Status, [string] $Until, [long] $AfterTicket = 0) {
    if ($Until -notin 'SpawnOrPlaying','Playing','Leading','Following') { return '' }
    if ($Status.keyPrompt) { return 'the game asks about a changed server key (TrustKey accepts it).' }
    if ($Status.passcodePrompt) { return 'the game asks for a passcode; type it in the game.' }
    if ($Until -ne 'SpawnOrPlaying' -and @($Status.spawnOptions).Count -gt 0) { return 'a starting location must be chosen (ChooseSpawn).' }
    if ($Status.failure -and !$Status.reconnecting -and [long]$Status.joinTicket -gt $AfterTicket) { return $Status.failure }
    ''
}
