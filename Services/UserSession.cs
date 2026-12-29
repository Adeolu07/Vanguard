using Tripfinity.Interfaces;
using Tripfinity.Models.Tables;

namespace Tripfinity.Services;

public class UserSession(IHttpContextAccessor accessor) : IUserSession
{
    private ISession Session => accessor.HttpContext!.Session;

    public async Task StartAsync(User user)
    {
        // Drop anything stored before authentication.
        Session.Clear();

        Session.SetInt32("userId", user.Id);
        Session.SetString("FirstName", user.FirstName);
        Session.SetString("Role", user.Role ?? "Passenger");

        if (user.Role == "Marshal")
        {
            Session.SetInt32("marshalId", user.Id);
            Session.SetString("marshalVehicleType", user.VehicleType ?? "");
            Session.SetString("marshalVehicleId", user.VehicleId ?? "");
        }

        await Session.CommitAsync();
    }

    public void End() => Session.Clear();
}
