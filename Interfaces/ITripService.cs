using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

public interface ITripService

{
    Task<BusTrip?> CreateBusTripAsync(CreateBusTripRequest request, int marshalId, string vehicleId);
    Task<RailwayTrip?> CreateRailwayTripAsync(CreateRailwayTripRequest request, int marshalId, string vehicleId);
    Task<TaxiTrip?> CreateTaxiTripAsync(CreateTaxiTripRequest request, int marshalId, string vehicleId);

    Task<ServiceResult> CancelTripAsync(TransportType transportType, int tripId, int marshalId, string reason);
    Task<bool> CommenceTripAsync(TransportType transportType, int tripId, int marshalId);
    // Add inside the interface, after CommenceTripAsync:
    Task<bool> EndTripAsync(TransportType transportType, int tripId, int marshalId);
}