using System.Text.Json.Serialization;

namespace NativeAotSaga;

[JsonSerializable(typeof(TripBookingRequest))]
[JsonSerializable(typeof(TripBookingResult))]
[JsonSerializable(typeof(FlightRequest))]
[JsonSerializable(typeof(HotelRequest))]
[JsonSerializable(typeof(CarRentalRequest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class AppJsonContext : JsonSerializerContext;
