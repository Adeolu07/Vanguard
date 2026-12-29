using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

/// <summary>Owns what is written to the browser session when someone signs in or out.</summary>
public interface IUserSession
{
    Task StartAsync(User user);
    void End();
}
