namespace Vulthil.SharedKernel.Http.Generator;

// A record that derives from a base record, and its value of the discriminator. The JSON can have the value as a number.
internal sealed record CaseModel(string Value, bool IsNumber, RecordModel Record);
