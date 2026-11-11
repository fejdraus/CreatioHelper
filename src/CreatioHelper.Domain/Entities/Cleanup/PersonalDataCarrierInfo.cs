using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record PersonalDataCarrierInfo(
    string Table,
    string Column,
    PersonalDataReason Reason,
    long Rows);
