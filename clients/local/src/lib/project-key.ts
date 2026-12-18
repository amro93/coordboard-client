// CB-1568: a project key as the board defines it (2-10 letters or digits, stored in capitals). Checked on the
// console's forms before the browser sign-in starts, so a typo like EXP-ENS stops at the field.
const PROJECT_KEY = /^[A-Z0-9]{2,10}$/;

export function projectKeyValid(value: string | null | undefined): boolean {
  return PROJECT_KEY.test((value ?? "").trim().toUpperCase());
}
