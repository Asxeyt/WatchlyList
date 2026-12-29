<?php
declare(strict_types=1);

namespace Watchly\Importer;

final class Log
{
    public static bool $quiet = false;

    public static function info(string $msg): void
    {
        if (!self::$quiet) {
            fwrite(STDOUT, '[' . date('H:i:s') . "] $msg\n");
        }
    }

    public static function warn(string $msg): void
    {
        fwrite(STDERR, '[' . date('H:i:s') . "] UYARI: $msg\n");
    }
}
