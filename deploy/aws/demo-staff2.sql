-- The sample data expects a fourth demo account (staff2@hr.local) that seed.sql does not create.
-- It starts with the same password as employee@hr.local; the sample data then fills in the real details.
SET NOCOUNT ON;

IF NOT EXISTS (SELECT 1 FROM Employees WHERE Email = N'staff2@hr.local')
    INSERT INTO Employees (EmployeeCode, FullName, Gender, DateOfBirth, Email, Phone, DepartmentId, PositionId, BranchId, ManagerId, ContractType, JoinDate, Status, EmergencyContact, EducationHistory, WorkExperience, BasicSalary)
    SELECT N'EMP002', N'Demo Staff 2', N'Female', '1997-02-14', N'staff2@hr.local', N'012000004', DepartmentId, PositionId, BranchId, NULL, ContractType, JoinDate, Status, EmergencyContact, EducationHistory, WorkExperience, BasicSalary
    FROM Employees WHERE Email = N'employee@hr.local';

IF NOT EXISTS (SELECT 1 FROM Users WHERE Email = N'staff2@hr.local')
    INSERT INTO Users (EmployeeId, RoleId, Email, PasswordHash, IsActive, MustChangePassword)
    SELECT e.Id, u.RoleId, e.Email, u.PasswordHash, 1, 0
    FROM Employees e CROSS JOIN Users u
    WHERE e.Email = N'staff2@hr.local' AND u.Email = N'employee@hr.local';
