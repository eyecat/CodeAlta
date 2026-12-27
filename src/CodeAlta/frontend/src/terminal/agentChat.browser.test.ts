import assert from "node:assert/strict";
import { writeFile } from "node:fs/promises";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

test("what came of an answer outlives its question, and every answer of a choice can be read", { skip: !browserExecutable, timeout: testLimit(90_000) }, async t => {
  const card = `document.querySelector(".agent-chat-question")`;
  const alert = `document.querySelector(".agent-chat-composer [role=alert]")`;
  const button = (text: string) => `[...${card}.querySelectorAll("button")].find(item => item.textContent.startsWith(${JSON.stringify(text)}))`;
  const page = await openReviewPage(new URL("./agentChat.mount.tsx", import.meta.url), `document.querySelector(".agent-chat")`);
  const ask = (question: unknown) => page.evaluate(`fixture.ask(${JSON.stringify(question)})`);
  const permission = (id: string, text: string) => ({ id, kind: "permission", title: "Bash", text, options: [] });
  const shot = async (name: string) => {
    if (!process.env.CODEALTA_SHOTS) return;
    const { data } = await page.command("Page.captureScreenshot", { format: "png", clip: { x: 0, y: 0, width: 340, height: 720, scale: 2 } });
    await writeFile(`${process.env.CODEALTA_SHOTS}/${name}.png`, Buffer.from(data, "base64"));
  };
  try {
    await t.test("a question that leaves before the host answers", async () => {
      await ask(permission("q1", "$ rm -r build"));
      await page.until(`${card} && ${button("Allow")}`);
      await page.evaluate(`${button("Allow")}.click()`);
      await page.until(`${button("Allow")}.disabled`);
      // Another question takes its place, then the host says that it does not know.
      await ask(permission("q2", "$ ls"));
      await page.until(`${card}.textContent.includes("$ ls")`);
      assert.equal(await page.evaluate(alert), null, "nothing is known yet");
      await page.evaluate(`fixture.finish("uncertain", "not_confirmed")`);
      await page.until(`${alert}?.textContent.includes("not known whether the answer arrived")`);
      assert.equal(await page.evaluate(`${card}.contains(${alert})`), false, "it is not said of the question that is shown now");
      assert.equal(await page.evaluate(`${button("Allow")}.disabled`), false, "the other question was not answered");
      await shot("agent-answer-uncertain");
      await ask(null);
      await page.until(`${card} === null`);
      assert.equal(await page.evaluate(`${alert}.textContent.includes("not known whether the answer arrived")`), true);
      await page.evaluate(`[...${alert}.querySelectorAll("button")].at(-1).click()`);
      await page.until(`${alert} === null`);
      assert.deepEqual(await page.value("fixture.answers"), ["q1:allow"]);
    });

    await t.test("two answers that are both waited for", async () => {
      for (const id of ["q5", "q6"]) {
        await ask({ ...permission(id, `$ ${id}`), title: id });
        await page.until(`${card}?.textContent.includes("$ ${id}")`);
        await page.evaluate(`${button("Deny")}.click()`);
      }
      // The host says of the first that it does not know, and of the second that it was given.
      await page.evaluate(`fixture.finish("uncertain", "not_reported")`);
      await page.until(`${alert}?.textContent.includes("has not said yet whose answer it took")`);
      await page.evaluate(`fixture.finish("answered", null)`);
      assert.equal(await page.evaluate(`${alert}.textContent.startsWith("q5: $ q5Your answer: Deny")`), true, "it says what was asked and answered");
      assert.equal(await page.evaluate(`[...${alert}.querySelectorAll("button")].every(item => item.scrollWidth <= item.clientWidth + 1 && item.getBoundingClientRect().right <= ${alert}.getBoundingClientRect().right + 1)`), true, "its buttons are whole beside a long text");
      await shot("agent-answer-not-reported");
      await page.evaluate(`[...${alert}.querySelectorAll("button")].at(-1).click()`);
      await page.until(`${alert} === null`);
    });

    await t.test("many answers that are not certain in a low panel", async () => {
      await page.evaluate(`document.querySelector("main").style.height = "200px"`);
      for (let index = 0; index < 12; index++) {
        await ask(permission(`m${index}`, `$ rm -r ${index}`));
        await page.until(`${card}?.textContent.includes("$ rm -r ${index}") && !${button("Allow")}.disabled`);
        await page.evaluate(`${button("Allow")}.click()`);
        await page.evaluate(`fixture.finish("uncertain", "not_confirmed")`);
      }
      await ask(null);
      const alerts = `[...document.querySelectorAll(".agent-chat-composer [role=alert]")]`;
      await page.until(`${card} === null && ${alerts}.length === 12`);
      const reached = await page.value<string[]>(`${alerts}.map(item => item.querySelectorAll("button")[1]).filter(item => {
        item.scrollIntoView({ block: "nearest" });
        const box = item.getBoundingClientRect(), pane = document.querySelector("main").getBoundingClientRect();
        return box.top >= pane.top && box.bottom <= pane.bottom && item.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2));
      }).map(item => item.parentElement.querySelector("strong").textContent)`);
      assert.deepEqual(reached, Array.from({ length: 12 }, (_, index) => `Bash: $ rm -r ${index}`), "each can be scrolled to and dismissed");
      assert.equal(await page.evaluate(`(() => { const box = document.querySelector(".agent-chat-composer textarea").getBoundingClientRect(), pane = document.querySelector("main").getBoundingClientRect(); return box.height > 20 && box.top >= pane.top && box.bottom <= pane.bottom; })()`), true, "the input stays in the panel");
      await shot("agent-answers-many");
      // A draft of many lines takes its share of the room: what sends it is reached too.
      await page.evaluate(`(() => { const input = document.querySelector(".agent-chat-composer textarea"); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(input, Array.from({ length: 8 }, (_, index) => "line " + index).join("\\n")); input.dispatchEvent(new Event("input", { bubbles: true })); })()`);
      await page.until(`document.querySelector(".agent-chat-composer textarea").rows === 8`);
      const within = (selector: string) => page.evaluate(`(() => { const item = ${selector}; item.scrollIntoView({ block: "nearest" });
        const box = item.getBoundingClientRect(), pane = document.querySelector("main").getBoundingClientRect();
        return box.top >= pane.top && box.bottom <= pane.bottom && item.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2)); })()`);
      assert.equal(await within(`document.querySelector(".agent-chat-send")`), true, "Send is in the panel");
      await shot("agent-answers-many-draft");
      assert.equal(await within(`${alerts}[11].querySelectorAll("button")[1]`), true, "and the last answer can still be dismissed");
      await page.evaluate(`(() => { const input = document.querySelector(".agent-chat-composer textarea"); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(input, ""); input.dispatchEvent(new Event("input", { bubbles: true })); })()`);
      for (let index = 12; index > 0; index--) {
        await page.evaluate(`${alerts}[0].querySelectorAll("button")[1].click()`);
        await page.until(`${alerts}.length === ${index - 1}`);
      }
      await page.evaluate(`document.querySelector("main").style.height = "720px"`);
    });

    await t.test("two requests that start alike, and a choice named as an answer to a request", async () => {
      const shared = "$ " + "same ".repeat(60);
      for (const [id, end] of [["p1", "first end"], ["p2", "second end"]]) {
        await ask(permission(id, shared + end));
        await page.until(`${card}?.textContent.includes("${end}")`);
        await page.evaluate(`${button("Allow")}.click()`);
        await page.evaluate(`fixture.finish("uncertain", "not_confirmed")`);
      }
      await ask({ id: "p3", kind: "choice", title: "", text: "Which?", options: [{ id: "o0", label: "allow", description: "" }, { id: "o1", label: "other", description: "" }] });
      await page.until(`${card}?.textContent.includes("Which?")`);
      await page.evaluate(`${button("allow")}.click()`);
      await page.evaluate(`fixture.finish("uncertain", "not_confirmed")`);
      await ask(null);
      const alerts = `[...document.querySelectorAll(".agent-chat-composer [role=alert]")]`;
      await page.until(`${card} === null && ${alerts}.length === 3`);
      const whole = `${alerts}.slice(0, 2).map(item => { const text = item.querySelector("summary"); return text.scrollHeight <= text.clientHeight + 1; })`;
      assert.deepEqual(await page.value(whole), [false, false]);
      await shot("agent-answers-alike");
      await page.evaluate(`${alerts}.slice(0, 2).forEach(item => item.querySelector("summary").click())`);
      await page.until(`${whole}.every(Boolean)`);
      await page.evaluate(`document.querySelector(".agent-chat-doubts").scrollTop = 60`);
      await shot("agent-answers-alike-open");
      assert.deepEqual(await page.value(`${alerts}.map(item => item.querySelector(".agent-chat-chosen").textContent)`), ["Your answer: Allow", "Your answer: Allow", "Your answer: allow"]);
      for (let left = 2; left >= 0; left--) {
        await page.evaluate(`${alerts}[0].querySelectorAll("button")[1].click()`);
        await page.until(`${alerts}.length === ${left}`);
      }
    });

    await t.test("eight long answers in a narrow pane", async () => {
      const options = Array.from({ length: 8 }, (_, index) => ({ id: `o${index}`, label: `${index} ${"long".repeat(20)}`, description: `What ${index} means: ${"word ".repeat(12)}end` }));
      await ask({ id: "q3", kind: "choice", title: "Color", text: "Which color?", options });
      await page.until(`${card}?.querySelectorAll("button").length === 8`);
      const cut = await page.value<string[]>(`[...${card}.querySelectorAll("button")].filter(item => {
        item.scrollIntoView({ block: "nearest" });
        const list = item.parentElement.getBoundingClientRect(), box = item.getBoundingClientRect(), text = item.querySelector("small").getBoundingClientRect();
        return item.scrollWidth > item.clientWidth + 1 || box.right > list.right + 1 || text.bottom > box.bottom - 2 || box.top < list.top - 1 || box.bottom > list.bottom + 1;
      }).map(item => item.textContent.slice(0, 8))`);
      assert.deepEqual(cut, [], "each is whole once it is scrolled to");
      await page.evaluate(`${card}.querySelector(".agent-chat-answers").scrollTop = 0`);
      await shot("agent-choice-long");
      await ask({ id: "q4", kind: "choice", title: "Color", text: "Which color?", options: [{ id: "o0", label: "Red", description: "warm" }, { id: "o1", label: "Blue", description: "cool" }, { id: "o2", label: "None", description: "" }] });
      await page.until(`${card}?.querySelectorAll("button").length === 3`);
      await shot("agent-choice");
      // A terminal panel of a few rows.
      await page.evaluate(`document.querySelector("main").style.height = "128px"`);
      const reached = await page.value<string[]>(`[...${card}.querySelectorAll("button")].filter(item => {
        item.scrollIntoView({ block: "nearest" });
        const box = item.getBoundingClientRect(), pane = document.querySelector("main").getBoundingClientRect();
        return box.top >= pane.top && box.bottom <= pane.bottom && item.contains(document.elementFromPoint(box.left + 12, box.top + box.height / 2));
      }).map(item => item.textContent)`);
      assert.deepEqual(reached, ["Redwarm", "Bluecool", "None"], "each can be scrolled to");
      await shot("agent-choice-low");
      await page.evaluate(`${button("Blue")}.click()`);
      assert.equal((await page.value<string[]>("fixture.answers")).at(-1), "q4:o1");
    });
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
