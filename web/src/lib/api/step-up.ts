type StepUpProblem = {
  code?: string;
  challenge?: string;
  actions?: { href?: string }[];
};

type Prompt = {
  kind: "verify" | "enroll";
  enrollmentUrl?: string;
  submit: (code: string) => Promise<boolean>;
  cancel: () => void;
};

const queue: Prompt[] = [];
const listeners = new Set<() => void>();

export const stepUpPrompts = {
  current: () => queue[0],
  subscribe(listener: () => void) {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
};
const notify = () => listeners.forEach((listener) => listener());

async function stepUpProblem(response: Response): Promise<StepUpProblem | undefined> {
  if (response.status !== 428 && response.status !== 403 && response.status !== 422) return;
  return response.clone().json().catch(() => undefined);
}

function enrollmentLink(problem: StepUpProblem) {
  const href = problem.actions?.[0]?.href;
  return href && /^https?:\/\//.test(href) ? href : undefined;
}

/** Capture the actual bytes and headers before the first send so the retry is the same request. */
export async function fetchWithStepUp(url: string, input: RequestInit): Promise<Response> {
  const headers = new Headers(input.headers);
  const send = (challenge?: string, code?: string) => {
    const nextHeaders = new Headers(headers);
    if (challenge && code) {
      nextHeaders.set("X-Two-Factor-Challenge", challenge);
      nextHeaders.set("X-Two-Factor-Code", code);
    }
    return fetch(url, { ...input, headers: nextHeaders });
  };

  const first = await send();
  const problem = await stepUpProblem(first);
  const enrollmentUrl = problem?.code === "step_up_enrollment_required" ? enrollmentLink(problem) : undefined;
  let challenge = problem?.code === "step_up_required" ? problem.challenge : undefined;
  if ((!challenge && !enrollmentUrl) || input.signal?.aborted) return first;

  return new Promise<Response>((resolve, reject) => {
    let finished = false;
    const finish = (response?: Response, error?: unknown) => {
      if (finished) return;
      finished = true;
      input.signal?.removeEventListener("abort", cancel);
      const index = queue.indexOf(prompt);
      if (index >= 0) queue.splice(index, 1);
      notify();
      if (response) resolve(response);
      else reject(error);
    };
    const cancel = () => finish(first);
    const prompt: Prompt = {
      kind: enrollmentUrl ? "enroll" : "verify",
      enrollmentUrl,
      cancel,
      async submit(code) {
        if (finished || !challenge) return true;
        try {
          const retried = await send(challenge, code);
          const failure = await stepUpProblem(retried);
          if (failure?.code === "step_up_invalid") {
            const renewed = await send();
            const next = await stepUpProblem(renewed);
            if (next?.code === "step_up_required" && next.challenge) {
              challenge = next.challenge;
              return false;
            }
            finish(renewed);
            return true;
          }
          finish(retried);
          return true;
        } catch (error) {
          finish(undefined, error);
          return true;
        }
      },
    };
    input.signal?.addEventListener("abort", cancel, { once: true });
    queue.push(prompt);
    notify();
  });
}
