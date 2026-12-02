using System.Runtime.CompilerServices;
using ChameLab.Sqlite;

namespace ChameLab.Tests;

internal static class SqliteInit
{
    [ModuleInitializer]
    internal static void Initialize() => NativeSqliteRegistration.Register();
}
