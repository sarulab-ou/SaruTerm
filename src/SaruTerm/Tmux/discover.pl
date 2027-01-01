# Embedded in SaruTerm, run via wsl.exe --exec /usr/bin/perl - <window>.
# STDIN becomes the control client's command channel after exec. EOF stops
# discovery even if the Windows application was terminated unexpectedly.
use strict;
use warnings;
use IO::Select;
my $window = shift;
my $tmux = '/usr/bin/tmux';
exit unless -x $tmux && -r '/proc/self/stat';
$| = 1;
binmode STDOUT;

sub contents {
    open my $fh, '<', $_[0] or return '';
    local $/;
    return <$fh> // '';
}

sub find_client {
    my ($pid) = @_;
    my $stat = contents("/proc/$pid/stat");
    return unless $stat =~ /^\d+ \(tmux: client\) \S+ \d+ (\d+) (\d+) (\d+) (-?\d+)/;
    my ($group, $sid, $tty, $fg) = ($1, $2, $3, $4);
    # WSL1 reports tpgid=0, Linux/WSL2 provides the foreground group.
    return if !$tty || ($fg > 0 && $group != $fg);
    # A child PTY (script, a nested terminal emulator or another tmux)
    # can inherit the same environment. Require the original WSL login
    # terminal and its marked shell, not just a matching client variable.
    return unless contents("/proc/$sid/comm") =~ /^(?:SessionLeader|init)\b/;
    my $ancestor = $pid;
    for (1..32) {
        my $parent = contents("/proc/$ancestor/stat");
        return unless $parent =~ /^\d+ \(.*\) \S+ (\d+) \d+ $sid $tty /;
        last if $1 == $sid;
        $ancestor = $1;
        return if $_ == 32;
    }
    return unless contents("/proc/$ancestor/environ") =~ /(?:^|\0)SARUTERM_WINDOW=\Q$window\E\0/;
    my $env = contents("/proc/$pid/environ");
    return if $env =~ /(?:^|\0)TMUX=./;
    my $tty_name = readlink("/proc/$pid/fd/0") // '';
    return unless $tty_name =~ m{^/dev/(?:pts/\d+|tty\d+)$};

    # Only try the socket selected by this client. Never enumerate tmux servers.
    my @argv = split /\0/, contents("/proc/$pid/cmdline");
    shift @argv;
    my @socket;
    while (@argv && $argv[0] =~ /^-/) {
        my $arg = shift @argv;
        last if $arg eq '--';
        if ($arg =~ /^-([LS])(.*)$/s) {
            my ($flag, $value) = ($1, $2);
            $value = shift @argv unless length $value;
            return unless defined $value && length $value;
            $value = "/proc/$pid/cwd/$value" if $flag eq 'S' && $value !~ m{^/};
            @socket = ("-$flag", $value);
        } elsif ($arg =~ /^-(?:f|c|T)$/) {
            shift @argv;
        }
    }
    local $ENV{TMUX_TMPDIR} = $1 if $env =~ /(?:^|\0)TMUX_TMPDIR=([^\0]+)\0/;
    delete $ENV{TMUX};
    my @command = ($tmux, '-N', '-u', @socket);
    # Check the exact PID and tty before attaching, then revalidate inside Control Mode.
    open my $clients, '-|', @command, 'list-clients', '-F',
        '#{client_pid} #{client_tty} #{client_control_mode} #{pid} #{session_id}' or return;
    my ($server, $session);
    while (<$clients>) {
        ($server, $session) = ($1, $2) if /^\Q$pid $tty_name\E 0 (\d+) (\$\d+)$/;
    }
    close $clients;
    return unless defined $server;
    my $server_stat = contents("/proc/$server/stat");
    return unless $server_stat =~ s/^\d+ \(tmux: server\) //;
    my $start = (split / /, $server_stat)[19]; # Linux stat field 22, after PID and comm.
    return unless defined $start && $start =~ /^\d+$/;
    print "SARUTERM $pid $tty_name $server $start $session\n";
    exec @command, '-C', 'attach-session', '-E', '-r', '-t', $session;
    exit 1;
}

my $input = IO::Select->new(\*STDIN);
do {
    for my $comm (glob '/proc/[0-9]*/comm') {
        next unless contents($comm) eq "tmux: client\n";
        find_client($1) if $comm =~ m{^/proc/(\d+)/};
    }
} until ($input->can_read(0.4));
__END__
